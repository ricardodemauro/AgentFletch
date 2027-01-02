using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Host-approved metadata for one of the registration's allowed SKILL.md snapshots.</summary>
public sealed record SkillSummary(string Id, string Description)
{
    public ImmutableArray<string> DeferredTools { get; init; } = [];
}

/// <summary>Explicit opt-in. A live predicate can narrow the immutable selection, never expand it.</summary>
public sealed class SkillMenu(IEnumerable<SkillSummary> entries, Func<ToolContext, string, bool>? permitted = null)
{
    public ImmutableArray<SkillSummary> Entries { get; } = [.. entries.OrderBy(e => e.Id, StringComparer.Ordinal)];
    public ImmutableArray<string> AlwaysInclude { get; init; } = [];
    public Func<ToolContext, string, bool>? MayDisclose { get; init; }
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

    internal bool Mapped(string name) => menu.Entries.Any(e => e.DeferredTools.Contains(name, StringComparer.Ordinal));

    internal bool Visible(ToolContext context, string id) => menu.Allows(context, id);

    internal bool CanSee(ToolContext context, string name) =>
        menu.Entries.Any(e => Authorized(context, name, e.Id));

    internal bool Authorized(ToolContext context, string name, string skill) =>
        menu.Entries.Any(e => e.Id == skill && e.DeferredTools.Contains(name, StringComparer.Ordinal))
            && menu.Allows(context, skill) && menu.MayDisclose?.Invoke(context, name) == true;

    internal IEnumerable<ITool> Tools(IReadOnlyDictionary<string, ToolDescriptor> registry)
    {
        if (menu.Entries.Length is < 1 or > 32 ||
            !menu.Entries.Select(e => e.Id).SequenceEqual(recipes.Keys.Order(StringComparer.Ordinal)) ||
            menu.Entries.Any(e => e.Id.Length > 64 || string.IsNullOrWhiteSpace(e.Description) ||
                e.Description.Length > 200 || e.Description.Any(char.IsControl)))
            throw new ArgumentException("Supply one short description per allowed skill.");
        foreach (var item in menu.Entries)
        {
            var names = item.DeferredTools;
            if (names.IsDefault || names.Length > 16 || names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
                names.Any(n => string.IsNullOrWhiteSpace(n) || Direct(n) || IsDiscovery(n) || n == "call_tool" ||
                    menu.MayDisclose == null || !registry.ContainsKey(n) && !IsControl(n)))
                throw new ArgumentException("Expected unique deferred tools with explicit disclosure policy.");
            var contracts = Contracts(item, registry).ToArray();
            if (JsonSerializer.SerializeToUtf8Bytes(contracts, ToolDescriptor.Json).Length > 16384)
                throw new InvalidDataException("Deferred schemas exceed the disclosure budget.");
        }
        foreach (var (id, body) in recipes)
            if (JsonSerializer.SerializeToUtf8Bytes(new Recipe(id, body, []), ToolDescriptor.Json).Length > 32768)
                throw new InvalidDataException("Recipe too large for discovery.");
        return [new ListSkills(menu), new LoadSkill(this, registry)];
    }

    internal bool Permits(ToolContext context, ToolCallBlock call) =>
        call.Name != "load_skill" || call.Arguments.TryGetProperty("skill_id", out var id) &&
        id.GetString() is { } key && recipes.ContainsKey(key) && menu.Allows(context, key);

    private sealed record Empty();
    private sealed record Selection(string skill_id);
    private sealed record Listing(string Id, string Description);
    private sealed record Contract(string Name, string Description, string JsonSchema);
    private sealed record Recipe(string SkillId, string Instructions, Contract[] Tools);

    internal static bool IsControl(string name) => HandoffPolicy.IsControl(name) ||
        name is LinkedPolicy.Ask or LinkedPolicy.Answer or LinkedPolicy.Delegate or LinkedPolicy.Detach;

    private static IEnumerable<Contract> Contracts(SkillSummary entry, IReadOnlyDictionary<string, ToolDescriptor> registry)
    {
        foreach (var name in entry.DeferredTools)
            if (registry.TryGetValue(name, out var descriptor))
                yield return new(name, descriptor.Declaration.Description, descriptor.Declaration.JsonSchema.GetRawText());
    }

    private sealed class ListSkills(SkillMenu menu) : ITool<Empty, Listing[]>
    {
        public string Name => "list_skills";
        public string Description => "List the available skill IDs and descriptions.";
        public ValueTask<Listing[]> ExecuteAsync(Empty input, ToolContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(menu.Entries.Where(e => menu.Allows(context, e.Id)).Select(e => new Listing(e.Id, e.Description)).ToArray());
    }

    private Recipe Read(string id, ToolContext context, IReadOnlyDictionary<string, ToolDescriptor> registry)
    {
        if (!menu.Allows(context, id))
            throw new UnauthorizedAccessException();
        var entry = menu.Entries.Single(e => e.Id == id);
        return new(id, recipes[id], [.. Contracts(entry, registry).Where(c => Authorized(context, c.Name, id))]);
    }

    private sealed class LoadSkill(SkillDiscovery source, IReadOnlyDictionary<string, ToolDescriptor> registry) : ITool<Selection, Recipe>
    {
        public string Name => "load_skill";
        public string Description => "Read one listed skill by exact ID for this run.";
        public ValueTask<Recipe> ExecuteAsync(Selection input, ToolContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(source.Read(input.skill_id, context, registry));
    }
}
