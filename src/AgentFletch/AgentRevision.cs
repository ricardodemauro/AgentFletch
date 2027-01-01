using System.Text;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>One trusted owner's private store. Expected binding is an opaque revision token,
/// including across divergent restores. Archive is terminal. No persisted grant or model client.</summary>
public interface IAgentRevisionStore
{
    ValueTask<AgentRevision> CreateAgentAsync(string name, string instructions, string profileId, CancellationToken token);
    ValueTask<AgentRevision> ReviseAgentAsync(Guid id, string expectedBinding, string name, string instructions, CancellationToken token);
    ValueTask<AgentRevision> ArchiveAgentAsync(Guid id, string expectedBinding, CancellationToken token);
    ValueTask<AgentRevision?> CurrentAgentAsync(Guid id, CancellationToken token);
    ValueTask<AgentRevision?> ReadAgentAsync(string binding, CancellationToken token);
}

/// <summary>Immutable local definition data. Binding pins the existing thread and all its ordinary runs.
/// ProfileId identifies a host-owned versioned model configuration, never an endpoint or a credential.</summary>
public sealed class AgentRevision
{
    internal const string Prefix = "af-revision:v1:";
    internal AgentRevision(Guid id, long revision, string binding, string name, string instructions,
        string profileId, bool archived, string? selection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(instructions);
        if (id == Guid.Empty || revision < 1 || !binding.StartsWith(Prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(binding.AsSpan(Prefix.Length), "N", out var stamp)
            || stamp == Guid.Empty || binding != Prefix + stamp.ToString("N"))
            throw new ArgumentException("Invalid agent revision.");
        if (name.Length > 64 || name.Trim() != name ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_')))
            throw new ArgumentException("Invalid agent name.");
        if (profileId.Length > 96 || profileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Invalid profile identifier.");
        if (instructions.Length > 8192 || new UTF8Encoding(false, true).GetByteCount(instructions) > 8192 ||
            instructions.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')))
            throw new ArgumentException("Invalid agent instructions.");
        Id = id;
        Revision = revision;
        Binding = binding;
        Name = name;
        Instructions = instructions;
        ProfileId = profileId;
        Archived = archived;
        Selection = selection;
        ReadScope = selection == null ? null : AgentReadScope.Decode(selection);
    }

    public Guid Id { get; }
    public long Revision { get; }
    public string Binding { get; }
    public string Name { get; }
    public string Instructions { get; }
    public string ProfileId { get; }
    internal string? Selection { get; }
    public AgentReadScope? ReadScope { get; }
    public bool Archived { get; }

    /// <summary>Only for ordinary tool-free chat. The host must return the same permitted client for
    /// this exact profile on each check, or null on revocation. Never resolve from a display label.</summary>
    public static async ValueTask<AgentRegistration> ResolveAsync(IAgentRevisionStore store, string binding,
        Func<Guid, string, IChatClient?> authorizedClient, CancellationToken token)
    {
        var snapshot = await store.ReadAgentAsync(binding, token);
        if (snapshot == null || snapshot.ReadScope != null || snapshot.Archived || snapshot.Binding != binding ||
            (await store.CurrentAgentAsync(snapshot.Id, token))?.Binding != binding ||
            authorizedClient(snapshot.Id, snapshot.ProfileId) is not { } client)
            throw new InvalidOperationException("Agent revision unavailable.");

        async ValueTask Check(ModelContext context, ModelNext next, CancellationToken cancellation)
        {
            if ((await store.CurrentAgentAsync(snapshot.Id, cancellation))?.Binding == binding &&
                ReferenceEquals(client, authorizedClient(snapshot.Id, snapshot.ProfileId)))
                next();
        }

        return new(new AgentDefinition(binding, snapshot.Instructions, client, limits: new(maxToolCalls: 0),
            middleware: new(model: [Check]))
        { RevisionStore = store, Identity = new(snapshot.Id.ToString("N"), snapshot.Name) });
    }

    /// <summary>Resolve a tool-free session revision. The host provides a credential-free placeholder,
    /// an exact live grant check and a per-request client. A missing client always rejects.</summary>
    public static async ValueTask<AgentRegistration> ResolveSessionAsync(IAgentRevisionStore store, string binding,
        IChatClient placeholder, RunLimits limits, Func<AgentRevision, bool> allowed,
        Func<ModelContext, IChatClient?> acquire, CancellationToken token, RunTelemetryMiddleware? telemetry = null)
    {
        if (limits.MaxToolCalls != 0 || limits.MaxModelCalls != 1)
            throw new ArgumentException("Expected one tool-free model call.", nameof(limits));
        var row = await store.ReadAgentAsync(binding, token);
        if (row is not { ReadScope: null, Archived: false } || row.Binding != binding || !await Current(token))
            throw new InvalidOperationException("Agent revision unavailable.");

        async ValueTask<bool> Current(CancellationToken cancellation) =>
            (await store.CurrentAgentAsync(row.Id, cancellation))?.Binding == binding && allowed(row);

        async ValueTask Check(ModelContext context, ModelNext next, CancellationToken cancellation)
        {
            if (await Current(cancellation) && acquire(context) is { } current)
                next(current);
        }

        return new(new AgentDefinition(binding, row.Instructions, placeholder, limits: limits,
            middleware: new(model: [Check]) { Telemetry = telemetry })
        {
            RevisionStore = store,
            RevisionAuthorized = Current,
            Identity = new(row.Id.ToString("N"), row.Name)
        });
    }
}
