using Microsoft.Extensions.AI;

namespace AgentFletch.Tools.FileSystem;

/// <summary>Trusted host binding for one exact ordinary revision in one private store.
/// Resolve only after owner confirmation. The host supplies an independent allowlist, stable
/// curated skill roots and a live check for the exact model, workspace and grant lifetime.
/// Changing the export behind an alias requires revocation and a fresh revision.</summary>
public static class RevisionReaders
{
    public static FileLimits Limits { get; } = new(FileBytes: 65536, ResultBytes: 4096, Depth: 5,
        Entries: 200, ScanBytes: 524288, Results: 20);

    public static async ValueTask<AgentRegistration> ResolveAsync(IAgentRevisionStore store, string binding,
        IChatClient model, Func<AgentRevision, bool> authorized, string? alias, string? workspaceParent,
        IEnumerable<string> permittedReaders, IEnumerable<SkillSummary> permittedSkills,
        string? skillRoot, string? globalSkillRoot, CancellationToken token)
    {
        var row = await store.ReadAgentAsync(binding, token);
        if (row is not { Archived: false, ReadScope: { } scope } || row.Binding != binding ||
            scope.Alias != alias || scope.Readers.Except(permittedReaders, StringComparer.Ordinal).Any())
            throw new InvalidOperationException("Read scope unavailable.");

        async ValueTask<bool> Current(CancellationToken cancellation)
        {
            if ((await store.CurrentAgentAsync(row.Id, cancellation))?.Binding != binding) return false;
            try { return authorized(row); }
            catch { return false; }
        }

        if (!await Current(token)) throw new InvalidOperationException("Read scope unavailable.");
        var menu = permittedSkills.Where(s => scope.Skills.Contains(s.Id, StringComparer.Ordinal)).ToArray();
        if (!scope.Skills.SequenceEqual(menu.Select(s => s.Id).Order(StringComparer.Ordinal)) ||
            menu.Any(s => !s.DeferredTools.IsEmpty))
            throw new InvalidOperationException("Read scope unavailable.");

        AgentWorkspace? workspace = null;
        IEnumerable<ITool> tools = [];
        if (alias != null)
        {
            workspace = new AgentWorkspace(Path.Combine(workspaceParent!, alias));
            tools = FileSystemTools.Create(workspace, [new("project", workspace.Root!)], Limits)
                .Where(t => scope.Readers.Contains(t.Name, StringComparer.Ordinal));
        }
        var definition = new AgentDefinition(binding, row.Instructions, model, tools)
        {
            RevisionStore = store,
            RevisionAuthorized = Current,
            Identity = new(row.Id.ToString("N"), row.Name)
        };
        var selection = new AgentRegistration(definition, allowedSkills: scope.Skills, skillRoot: skillRoot, workspace: workspace)
        {
            OnDemand = menu.Length == 0 ? null : new SkillMenu(menu)
        };
        // Freeze the authorized recipes once. A later registry cannot substitute a global root.
        var resolved = AgentSkills.Resolve(selection, globalSkillRoot == null ? null : AgentWorkspace.Normalize(globalSkillRoot));
        return new AgentRegistration(resolved.Definition, allowedSkills: scope.Skills, workspace: workspace)
        {
            OnDemand = resolved.OnDemand,
            PinnedReadScope = true
        };
    }
}
