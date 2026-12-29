using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;

// A startup snapshot under the operator's private data directory. Only names
// and packaged recipe IDs are configurable. A name alone is never a binding.
internal sealed record WorkspaceAgents(int Version, string Workspace, WorkspaceAgents.Entry[] Agents)
{
    internal sealed record Entry(string Name, string Skill);
    private const string Plan = "test-plan-v1", Brief = "project-brief-v1";
    private const string Separator = " · ";
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 4
    };

    private static bool ValidName(string name) => name.Length is > 0 and <= 24 &&
        char.IsAsciiLetterOrDigit(name[0]) && name[^1] != ' ' && !name.Contains("  ", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_');

    public static Dictionary<string, string?> Load(string directory, string alias, bool legacyPlan)
    {
        var choices = new Dictionary<string, string?> { ["Workspace · " + alias] = null };
        if (legacyPlan) choices.Add("Workspace · Test plan v1 · " + alias, Plan);
        var file = new FileInfo(Path.Combine(directory, "agents.json"));
        if (file.LinkTarget != null) throw Invalid();
        try
        {
            if (file.Length is < 1 or > 4096) throw Invalid();
        }
        catch (FileNotFoundException) { return choices; }

        using var stream = file.OpenRead();
        var bytes = new byte[file.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid();
        WorkspaceAgents? catalog;
        try { catalog = JsonSerializer.Deserialize<WorkspaceAgents>(bytes, Strict); }
        catch (JsonException) { throw Invalid(); }
        if (catalog is not { Version: 1, Agents.Length: <= 8 } || catalog.Workspace != alias) throw Invalid();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in catalog.Agents)
        {
            if (entry == null || !ValidName(entry.Name) || !names.Add(entry.Name)) throw Invalid();
            var label = entry.Skill switch { Plan => "Test plan v1", Brief => "Project brief v1", _ => throw Invalid() };
            var agent = string.Join(Separator, "Workspace", entry.Name, label, alias);
            if (Encoding.UTF8.GetByteCount(agent + "/" + DirectoryProfile.Route) > 128) throw Invalid();
            choices.Add(agent, entry.Skill);
        }
        return choices;

        static InvalidDataException Invalid() => new("Invalid agents.json. Check version, workspace, agent names and skill grants.");
    }

    public static bool Named(string agent, string alias) =>
        agent.Split(Separator) is ["Workspace", var name, "Test plan v1" or "Project brief v1", var workspace] &&
        workspace == alias && ValidName(name);

    public static AgentDefinition Resolve(AgentDefinition definition, string skill)
    {
        var root = AppContext.BaseDirectory;
        var registration = new AgentRegistration(definition, allowedSkills: [skill],
            skillRoot: skill == Plan ? Path.Combine(root, "Skills") : null);
        return new AgentRegistry([registration], globalSkillRoot: skill == Brief ? Path.Combine(root, "SharedSkills") : null)
            .Get(definition.Id).Definition;
    }
}
