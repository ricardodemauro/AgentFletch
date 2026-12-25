using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Reusable configuration. The caller owns the model and tools and must
/// supply instances safe to use concurrently across independent threads.</summary>
public sealed class AgentDefinition
{
    public AgentDefinition(string id, string instructions, IChatClient model,
        IEnumerable<ITool>? tools = null, RunLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(instructions);
        ArgumentNullException.ThrowIfNull(model);
        Id = id;
        Instructions = instructions;
        Model = model;
        Limits = limits ?? new RunLimits();
        Tools = tools?.ToImmutableArray() ?? [];

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in Tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Name);
            if (!names.Add(tool.Name))
                throw new ArgumentException($"Duplicate tool name '{tool.Name}'.", nameof(tools));

            var contracts = tool.GetType().GetInterfaces()
                .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ITool<,>))
                .ToArray();
            if (contracts.Length != 1 ||
                !contracts[0].GenericTypeArguments.SequenceEqual([tool.InputType, tool.OutputType]))
                throw new ArgumentException("A tool must implement one matching typed contract.", nameof(tools));
        }
    }

    public string Id { get; }
    public string Instructions { get; }
    public IChatClient Model { get; }
    public ImmutableArray<ITool> Tools { get; }
    public RunLimits Limits { get; }
}

public sealed class RunLimits
{
    public RunLimits(int maxModelCalls = 8, int maxToolCalls = 12, TimeSpan? timeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxModelCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(maxToolCalls);
        Timeout = timeout ?? TimeSpan.FromMinutes(2);
        if (Timeout <= TimeSpan.Zero || Timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        MaxModelCalls = maxModelCalls;
        MaxToolCalls = maxToolCalls;
    }

    public int MaxModelCalls { get; }
    public int MaxToolCalls { get; }
    public TimeSpan Timeout { get; }
}
