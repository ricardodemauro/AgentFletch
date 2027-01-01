using System.Collections.Immutable;
using System.Text;

namespace AgentFletch;

/// <summary>Optional application metadata. The host controls all resource access and coordination.</summary>
public sealed class AgentWorkspace
{
    public AgentWorkspace(string? root = null, IEnumerable<string>? sharedRoots = null)
    {
        Root = root is null ? null : Normalize(root);
        SharedRoots = sharedRoots?.Select(Normalize).ToImmutableArray() ?? [];
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (Root != null)
            paths.Add(Root);
        if (SharedRoots.Any(path => !paths.Add(path)))
            throw new ArgumentException("Duplicate workspace path.", nameof(sharedRoots));
    }

    public string? Root { get; }
    public ImmutableArray<string> SharedRoots { get; }

    internal static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.Split('/', '\\').Contains(".."))
            throw new ArgumentException("Expected an absolute path without traversal.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}

/// <summary>Immutable application grants for a predefined agent. Omitted lists grant nothing.</summary>
public sealed class AgentRegistration
{
    // Lossy UTF-8 conversion could turn an invalid owner or target into a different registered ID.
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public AgentRegistration(AgentDefinition definition,
        IEnumerable<string>? allowedTargets = null, IEnumerable<string>? allowedSkills = null,
        string? skillRoot = null, AgentWorkspace? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        StrictUtf8.GetByteCount(definition.Id);
        Definition = definition;
        AllowedTargets = Snapshot(allowedTargets, nameof(allowedTargets));
        foreach (var id in AllowedTargets)
            StrictUtf8.GetByteCount(id);
        AllowedSkills = Snapshot(allowedSkills, nameof(allowedSkills));
        foreach (var id in AllowedSkills)
            AgentSkills.ValidateId(id);
        SkillRoot = skillRoot is null ? null : AgentWorkspace.Normalize(skillRoot);
        Workspace = workspace;
    }

    internal bool PinnedLink { get; init; }
    internal bool PinnedReadScope { get; init; }
    public SkillMenu? OnDemand { get; init; }
    public AgentDefinition Definition { get; }
    public ImmutableArray<string> AllowedTargets { get; }
    public ImmutableArray<string> AllowedSkills { get; }
    public string? SkillRoot { get; }
    public AgentWorkspace? Workspace { get; }

    private static ImmutableArray<string> Snapshot(IEnumerable<string>? ids, string parameter)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = ids?.ToImmutableArray() ?? [];
        foreach (var id in values)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id, parameter);
            if (!seen.Add(id))
                throw new ArgumentException("Duplicate grant.", parameter);
        }
        return values;
    }
}
