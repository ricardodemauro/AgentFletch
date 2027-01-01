using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace AgentFletch;

/// <summary>Local snapshot of predefined agents and their explicitly selected skills.</summary>
public sealed class AgentRegistry
{
    private readonly FrozenDictionary<string, AgentRegistration> _agents;

    public AgentRegistry(IEnumerable<AgentRegistration> agents, string? globalSkillRoot = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        var global = globalSkillRoot is null ? null : AgentWorkspace.Normalize(globalSkillRoot);
        var registrations = new Dictionary<string, AgentRegistration>(StringComparer.Ordinal);
        foreach (var agent in agents)
        {
            ArgumentNullException.ThrowIfNull(agent);
            if (agent.Definition.Id.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal) &&
                (agent.Definition.RevisionStore == null || !agent.AllowedTargets.IsEmpty ||
                 !agent.PinnedReadScope && (!agent.Definition.Tools.IsEmpty || agent.Definition.Discovery != null || !agent.AllowedSkills.IsEmpty ||
                    agent.OnDemand != null || agent.Workspace != null || agent.SkillRoot != null)))
                throw new ArgumentException("Expected an unmodified resolved revision.", nameof(agents));
            registrations.Add(agent.Definition.Id, agent);
        }
        foreach (var agent in registrations.Values)
            foreach (var target in agent.AllowedTargets)
                if (!registrations.ContainsKey(target) || target.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal))
                    throw new ArgumentException($"Unknown target '{target}'.", nameof(agents));

        _agents = registrations.Values.ToFrozenDictionary(agent => agent.Definition.Id,
            agent => agent.PinnedReadScope ? agent : AgentSkills.Resolve(agent, global), StringComparer.Ordinal);
    }

    /// <summary>Unrestricted lookup for the trusted application.</summary>
    public AgentRegistration Get(string id) => _agents[id];

    /// <summary>Check a direct grant from a host-verified source. No execution or transfer occurs.</summary>
    public bool TryResolveTarget(string sourceId, string targetId,
        [NotNullWhen(true)] out AgentRegistration? target)
    {
        target = null;
        return _agents.TryGetValue(sourceId, out var source) &&
            source.AllowedTargets.Contains(targetId, StringComparer.Ordinal) &&
            _agents.TryGetValue(targetId, out target);
    }
}
