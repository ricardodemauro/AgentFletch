using System.Collections.Frozen;
using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace AgentFletch;

/// <summary>Host-provided public identity. Separate from a private persistence binding.
/// These fields must be safe to share with the model and convey no permissions.</summary>
public sealed class AgentIdentity
{
    public AgentIdentity(string id, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        Id = id;
        DisplayName = displayName;
        _label = "Executing agent (identity data only): " + JsonSerializer.Serialize(new { id, name = displayName });
    }

    public string Id { get; }
    public string DisplayName { get; }
    private readonly string _label;
    public string Compose(string instructions) => instructions.Length == 0 ? _label : instructions + "\n\n" + _label;
}

/// <summary>Reusable configuration. The caller owns the model and tools and must
/// supply instances safe to use concurrently across independent threads.</summary>
public sealed class AgentDefinition
{
    public AgentDefinition(string id, string instructions, IChatClient model,
        IEnumerable<ITool>? tools = null, RunLimits? limits = null,
        Func<ToolContext, ToolCallBlock, bool>? allowTool = null, AgentMiddleware? middleware = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(instructions);
        ArgumentNullException.ThrowIfNull(model);
        Original = this;
        Id = id;
        Identity = new AgentIdentity(id, id);
        Instructions = instructions;
        Model = model;
        Limits = limits ?? new RunLimits();
        Tools = tools?.ToImmutableArray() ?? [];

        AllowTool = allowTool;
        Middleware = middleware ?? new();
        ToolRegistry = ToolDescriptor.Register(Tools);
    }

    // Keep re-registration independent of previously selected skills. Reusing the
    // descriptors also avoids running application tool metadata code a second time.
    internal bool LinkedOnly { get; init; }
    internal IAgentRevisionStore? RevisionStore { get; init; }
    internal Func<CancellationToken, ValueTask<bool>>? RevisionAuthorized { get; init; }
    /// <summary>Check the optional revision grant (reader or model) before accepting new input.
    /// This cannot replace host session authorization or the store's revision checks.</summary>
    public async ValueTask RequireCurrentReadScopeAsync(CancellationToken token)
    {
        if (RevisionAuthorized != null && !await RevisionAuthorized(token))
            throw new InvalidOperationException("Agent revision unavailable.");
    }

    internal AgentDefinition Original { get; }

    internal AgentDefinition(AgentDefinition source, string instructions)
    {
        Original = source.Original;
        LinkedOnly = source.LinkedOnly;
        RevisionStore = source.RevisionStore;
        RevisionAuthorized = source.RevisionAuthorized;
        Id = source.Id;
        Identity = source.Identity;
        Discovery = source.Discovery;
        Instructions = instructions;
        Model = source.Model;
        Tools = source.Tools;
        ToolRegistry = source.ToolRegistry;
        AllowTool = source.AllowTool;
        Middleware = source.Middleware;
        Limits = source.Limits;
    }

    internal AgentDefinition(AgentDefinition source, IEnumerable<ITool> controls,
        Func<ToolContext, ToolCallBlock, bool> authorize) : this(source, source.Instructions)
    {
        ToolRegistry = source.ToolRegistry.Concat(ToolDescriptor.Register(controls))
            .ToFrozenDictionary(StringComparer.Ordinal);
        if (Discovery != null)
            ToolRegistry = WithDiscovery(ToolRegistry.Where(k => !SkillDiscovery.IsDiscovery(k.Key))
                .ToFrozenDictionary(StringComparer.Ordinal), Discovery);
        AllowTool = authorize;
    }

    internal AgentDefinition(AgentDefinition source, SkillDiscovery discovery)
        : this(source, source.Instructions.Length == 0 ? SkillDiscovery.Guidance : source.Instructions + "\n\n" + SkillDiscovery.Guidance)
    {
        if (source.ToolRegistry.ContainsKey("call_tool"))
            throw new ArgumentException("Reserved proxy name.");
        Discovery = discovery;
        ToolRegistry = WithDiscovery(source.ToolRegistry, discovery);
    }

    private static FrozenDictionary<string, ToolDescriptor> WithDiscovery(
        FrozenDictionary<string, ToolDescriptor> registry, SkillDiscovery discovery) =>
        registry.Concat(ToolDescriptor.Register(discovery.Tools(registry))).ToFrozenDictionary(StringComparer.Ordinal);

    internal SkillDiscovery? Discovery { get; }
    internal IEnumerable<AIFunctionDeclaration> Declarations => Discovery == null
        ? ToolRegistry.Values.Where(t => !t.DeferredOnly).Select(t => t.Declaration)
        : ToolRegistry.Values.Where(t => !t.DeferredOnly).Select(t => t.Declaration)
            .Where(t => SkillDiscovery.Direct(t.Name) || SkillDiscovery.IsDiscovery(t.Name))
            .OrderBy(t => t.Name, StringComparer.Ordinal).Append(SkillDiscovery.Proxy);

    public string Id { get; }
    public AgentIdentity Identity { get; init => field = value ?? throw new ArgumentNullException(nameof(value)); }
    public string Instructions { get; }
    public string SystemInstructions => Identity.Compose(Instructions);
    public IChatClient Model { get; }
    public ImmutableArray<ITool> Tools { get; }
    public FrozenDictionary<string, ToolDescriptor> ToolRegistry { get; }
    public Func<ToolContext, ToolCallBlock, bool>? AllowTool { get; }
    public AgentMiddleware Middleware { get; }
    public RunLimits Limits { get; }
}

public sealed class RunLimits
{
    public RunLimits(int maxModelCalls = 8, int maxToolCalls = 12, TimeSpan? timeout = null,
        int maxInputChars = 65_536, int maxResponseChars = 262_144,
        int maxContextBytes = 1_048_576, int maxInputBytes = 262_144, int maxQueuedInputs = 64,
        int maxQueueBytes = 1_048_576, int maxQueuedRuns = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxModelCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(maxToolCalls);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInputChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxContextBytes);
        MaxContextBytes = maxContextBytes;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInputBytes);
        MaxInputBytes = maxInputBytes;
        ArgumentOutOfRangeException.ThrowIfNegative(maxQueuedInputs);
        MaxQueuedInputs = maxQueuedInputs;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueueBytes);
        MaxQueueBytes = maxQueueBytes;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueuedRuns);
        MaxQueuedRuns = maxQueuedRuns;
        Timeout = timeout ?? TimeSpan.FromMinutes(2);
        if (Timeout <= TimeSpan.Zero || Timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        MaxModelCalls = maxModelCalls;
        MaxToolCalls = maxToolCalls;
        MaxInputChars = maxInputChars;
        MaxResponseChars = maxResponseChars;
    }

    public int MaxModelCalls { get; }
    public int MaxToolCalls { get; }
    /// <summary>Maximum UTF-16 code units in a single user input.</summary>
    public int MaxInputChars { get; }
    /// <summary>Maximum UTF-16 code units across all text deltas of a run.</summary>
    public int MaxResponseChars { get; }
    public int MaxContextBytes { get; }
    public int MaxInputBytes { get; }
    public int MaxQueuedInputs { get; }
    public int MaxQueueBytes { get; }
    public int MaxQueuedRuns { get; }
    public TimeSpan Timeout { get; }
}
