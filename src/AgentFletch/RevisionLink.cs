using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>One trusted host export of a scripted parent and a tool-free local target.
/// Change generation on replacement. Persist ProfileId only after explicit owner review.
/// This identifies a selection, never an execution grant.</summary>
public sealed class RevisionLink
{
    public RevisionLink(string targetId, Guid generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        if (targetId.Length > 48 || targetId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Expected a public target alias.", nameof(targetId));
        if (generation == Guid.Empty) throw new ArgumentException("Expected an export generation.", nameof(generation));
        TargetId = targetId;
        ProfileId = $"linked-v1-{targetId}-{generation:N}";
    }

    public string TargetId { get; }
    public string ProfileId { get; }

    /// <summary>The host owns both local clients and a stable, trusted delegation-v1 recipe.
    /// Check the paired owner's grant for this exact revision and the target's independent
    /// availability with separate cancellable lifetimes. Cancel before replacement,
    /// logout or expiry. Never restore approval from a stored selection.</summary>
    public async ValueTask<(AgentRunner Runner, AgentDefinition Parent)> ResolveAsync(
        IQueuedAgentStore store, string binding, IChatClient parent, IChatClient child, string skillRoot,
        Func<AgentRevision, CancellationToken> ownerGrant, CancellationToken targetGrant, CancellationToken token)
    {
        if (store is not IAgentRevisionStore revisions || store is not IPersistentTaskStore ||
            !store.OwnsRevisions(revisions))
            throw new NotSupportedException("A single persistent revision and task store is required.");
        var row = await revisions.ReadAgentAsync(binding, token);
        if (row is not { Archived: false, ReadScope: null } || row.Binding != binding ||
            row.ProfileId != ProfileId)
            throw new InvalidOperationException("Linked revision unavailable.");

        var session = ownerGrant(row);
        if (!session.CanBeCanceled || !targetGrant.CanBeCanceled || session == targetGrant || !await Current(token))
            throw new InvalidOperationException("Independent owner and target grants required.");

        bool Granted() => !session.IsCancellationRequested && !targetGrant.IsCancellationRequested;

        async ValueTask<bool> Current(CancellationToken cancellation) =>
            (await revisions.CurrentAgentAsync(row.Id, cancellation))?.Binding == binding && Granted();

        const string skill = "delegation-v1";
        var source = new AgentDefinition(binding, row.Instructions, parent,
            limits: new(maxModelCalls: 4, maxToolCalls: 3, maxInputChars: 4096, maxContextBytes: 32768),
            allowTool: (_, call) => Granted() && (SkillDiscovery.IsDiscovery(call.Name) ||
                call.Name == LinkedPolicy.Delegate && (!call.Arguments.TryGetProperty("continue_parent", out var flag) ||
                    flag.ValueKind == System.Text.Json.JsonValueKind.False)))
        {
            Identity = new(row.Id.ToString("N"), row.Name),
            RevisionStore = revisions,
            RevisionAuthorized = Current,
            LinkedOnly = true
        };
        var registration = new AgentRegistration(source, [TargetId], [skill], skillRoot)
        {
            PinnedLink = true,
            OnDemand = new([new(skill, "Assign one linked task to " + TargetId + " with no history.")
                { DeferredTools = [LinkedPolicy.Delegate] }], (_, _) => Granted())
            { MayDisclose = (_, name) => name == LinkedPolicy.Delegate && Granted() }
        };
        var target = new AgentDefinition(TargetId, "Return a local result for the supplied task brief.", child,
            limits: new(maxModelCalls: 1, maxToolCalls: 0, maxInputChars: 4096, maxResponseChars: 2048, maxContextBytes: 8192))
        { RevisionAuthorized = Current, LinkedOnly = true };
        var registry = new AgentRegistry([registration, new(target)]);
        var runner = AgentRunner.CreateLinked(store, registry, [new(binding, TargetId)],
            new(MaxDepth: 1, MaxOpenTasks: 1, MaxTasksPerEpisode: 1));
        return (runner, registry.Get(binding).Definition);
    }
}
