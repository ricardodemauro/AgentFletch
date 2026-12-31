using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;

// A startup snapshot under the operator's private data directory. Only names
// and packaged recipe IDs are configurable. A name alone is never a binding.
internal sealed record WorkspaceAgents(int Version, string Workspace, WorkspaceAgents.Entry[] Agents, JsonElement Linked = default, JsonElement Detached = default, JsonElement Handoff = default)
{
    internal sealed record Entry(string Name, JsonElement Skill = default, JsonElement Skills = default);
    private const string Plan = "test-plan-v1", Brief = "project-brief-v1";
    private const string PlanLabel = "Test plan v1", BriefLabel = "Project brief v1";
    private const string Combined = BriefLabel + " + " + PlanLabel;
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

    internal static string PublicName(string choice) =>
        choice.Split(Separator) is [_, var name, _, _] ? name : "Workspace";

    private static bool ValidName(string name) => name.Length is > 0 and <= 24 &&
        char.IsAsciiLetterOrDigit(name[0]) && name[^1] != ' ' && !name.Contains("  ", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_');

    public static Dictionary<string, string[]> Load(string directory, string alias, bool legacyPlan, out List<ReviewEdge> edges)
    {
        edges = [];
        var choices = new Dictionary<string, string[]> { ["Workspace · " + alias] = [] };
        if (legacyPlan) choices.Add("Workspace · Test plan v1 · " + alias, [Plan]);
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
        if (catalog is not { Version: 1 or 2, Agents.Length: <= 8 } || catalog.Workspace != alias) throw Invalid();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in catalog.Agents)
        {
            if (entry == null || !ValidName(entry.Name) || !names.Add(entry.Name)) throw Invalid();
            var skills = Grants(catalog.Version, entry);
            var label = string.Join(" + ", skills.Select(id => id == Brief ? BriefLabel : PlanLabel));
            var agent = string.Join(Separator, "Workspace", entry.Name, label, alias);
            if (Encoding.UTF8.GetByteCount(agent + "/" + DirectoryProfile.Route) > 128) throw Invalid();
            choices.Add(agent, skills);
        }
        var routes = edges;
        AddEdge(catalog.Linked, ReviewMode.Linked);
        AddEdge(catalog.Detached, ReviewMode.Detached);
        AddEdge(catalog.Handoff, ReviewMode.Handoff);
        return choices;

        void AddEdge(JsonElement element, ReviewMode mode)
        {
            if (element.ValueKind == JsonValueKind.Undefined) return;
            ReviewEdge? edge;
            try { edge = element.Deserialize<ReviewEdge>(Strict); }
            catch (JsonException) { throw Invalid(); }
            if (catalog.Version != 2 || edge == null || edge.Workspace != alias ||
                !ValidName(edge.Parent) || !ValidName(edge.Child) ||
                choices.GetValueOrDefault($"Workspace · {edge.Parent} · {PlanLabel} · {alias}") is not [Plan] ||
                choices.GetValueOrDefault($"Workspace · {edge.Child} · {BriefLabel} · {alias}") is not [Brief])
                throw Invalid();
            routes.Add(edge with { Mode = mode });
        }

        static string[] Grants(int version, Entry entry)
        {
            var (_, single, many) = entry;
            if (version == 1 && single.ValueKind == JsonValueKind.String && many.ValueKind == JsonValueKind.Undefined)
                return [Approved(single)];
            if (version != 2 || single.ValueKind != JsonValueKind.Undefined || many.ValueKind != JsonValueKind.Array ||
                many.GetArrayLength() is < 1 or > 2) throw Invalid();
            var ids = many.EnumerateArray().Select(Approved).Order(StringComparer.Ordinal).ToArray();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw Invalid();
            return ids;
        }

        static string Approved(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && value.GetString() is string id && id is Brief or Plan
                ? id : throw Invalid();

        static InvalidDataException Invalid() => new("Invalid agents.json. Check version, workspace, agent names and skill grants.");
    }

    public static bool Named(string agent, string alias) =>
        agent.Split(Separator) is ["Workspace", var name, PlanLabel or BriefLabel or Combined, var workspace] &&
        workspace == alias && ValidName(name);

    internal static (string? Local, string? Shared) Roots(string[] skills)
    {
        var local = skills.Contains(Plan) ? Path.Combine(AppContext.BaseDirectory, "Skills") : null;
        var shared = skills.Contains(Brief) ? Path.Combine(AppContext.BaseDirectory, "SharedSkills") : null;
        // Registry lookup prefers local entries, then falls back to shared ones.
        // Neither packaged recipe may be substituted from the other scope.
        if (local != null && shared != null &&
            (Directory.EnumerateFileSystemEntries(local, Brief).Any() ||
             Directory.EnumerateFileSystemEntries(shared, Plan).Any()))
            throw new InvalidDataException("Conflicting packaged skill scopes.");
        return (local, shared);
    }

    public static AgentDefinition Resolve(AgentDefinition definition, string[] skills)
    {
        var (local, shared) = Roots(skills);
        var registration = new AgentRegistration(definition, allowedSkills: skills, skillRoot: local);
        return new AgentRegistry([registration], globalSkillRoot: shared).Get(definition.Id).Definition;
    }
}
