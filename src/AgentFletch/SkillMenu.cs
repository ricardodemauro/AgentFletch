using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Host-approved metadata for one of the registration's allowed SKILL.md snapshots.</summary>
public sealed record SkillSummary(string Id, string Description);

/// <summary>Explicit opt-in. A live predicate can narrow the immutable selection, never expand it.</summary>
public sealed class SkillMenu(IEnumerable<SkillSummary> entries, Func<ToolContext, string, bool>? permitted = null)
{
    public ImmutableArray<SkillSummary> Entries { get; } = [.. entries.OrderBy(e => e.Id, StringComparer.Ordinal)];
    internal bool Allows(ToolContext context, string id) => permitted?.Invoke(context, id) != false;
}

internal sealed class SkillDiscovery(SkillMenu menu, IReadOnlyDictionary<string, string> recipes)
{
    internal const string Guidance = "## Skills\nSkills are reusable instructions that help you perform specialized tasks. Use list_skills to discover available skills. When a skill is relevant to your task, use load_skill to read and follow its instructions.";
    internal static readonly AIFunctionDeclaration Proxy = new ToolDescriptor.Function("call_tool",
        "Invoke a deferred tool described in a loaded skill. Supply the exact name and a JSON arguments object following the documented schema. Returns a structured result or error. Do not guess names or use this for direct native tools.",
        JsonElement.Parse("""{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"],"additionalProperties":false}"""));

    internal static bool Direct(string name) => name is "glob" or "grep" or "read_file" or "write_file" or "edit_file" or "write_todo";
    internal static bool IsDiscovery(string name) => name is "list_skills" or "load_skill";

    internal IEnumerable<ITool> Tools()
    {
        if (menu.Entries.Length is < 1 or > 32 ||
            !menu.Entries.Select(e => e.Id).SequenceEqual(recipes.Keys.Order(StringComparer.Ordinal)) ||
            menu.Entries.Any(e => e.Id.Length > 64 || string.IsNullOrWhiteSpace(e.Description) ||
                e.Description.Length > 200 || e.Description.Any(char.IsControl)))
            throw new ArgumentException("Supply one short description per allowed skill.");
        foreach (var (id, body) in recipes)
            if (JsonSerializer.SerializeToUtf8Bytes(new Recipe(id, body), ToolDescriptor.Json).Length > 32768)
                throw new InvalidDataException("Recipe too large for discovery.");
        return [new ListSkills(menu), new LoadSkill(this)];
    }

    internal bool Permits(ToolContext context, ToolCallBlock call) =>
        call.Name != "load_skill" || call.Arguments.TryGetProperty("skill_id", out var id) &&
        id.GetString() is { } key && recipes.ContainsKey(key) && menu.Allows(context, key);

    private sealed record Empty();
    private sealed record Selection(string skill_id);
    private sealed record Recipe(string SkillId, string Instructions);

    private sealed class ListSkills(SkillMenu menu) : ITool<Empty, SkillSummary[]>
    {
        public string Name => "list_skills";
        public string Description => "List the available skill IDs and descriptions.";
        public ValueTask<SkillSummary[]> ExecuteAsync(Empty input, ToolContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(menu.Entries.Where(e => menu.Allows(context, e.Id)).ToArray());
    }

    private Recipe Read(string id, ToolContext context) => menu.Allows(context, id)
        ? new(id, recipes[id]) : throw new UnauthorizedAccessException();

    private sealed class LoadSkill(SkillDiscovery source) : ITool<Selection, Recipe>
    {
        public string Name => "load_skill";
        public string Description => "Read one listed skill by exact ID for this run.";
        public ValueTask<Recipe> ExecuteAsync(Selection input, ToolContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(source.Read(input.skill_id, context));
    }
}
