using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentFletch;

// One instance per ExecuteAsync. Only native, durably settled load results add disclosures.
internal sealed class DeferredCalls(SkillDiscovery discovery)
{
    private readonly HashSet<(string Name, string Skill)> _loaded = [];

    private readonly List<(ToolContext Context, string Skill, string? Name)> _visible = [];
    public bool StillVisible() => _visible.All(v => v.Name == null
        ? discovery.Visible(v.Context, v.Skill) : discovery.Authorized(v.Context, v.Name, v.Skill));

    public void Observe(ToolResultBlock result, ToolContext context)
    {
        if (result is { Name: "list_skills", IsError: false, Details: { } list })
            foreach (var entry in list.EnumerateArray())
                _visible.Add((context, entry.GetProperty("id").GetString()!, null));
        if (result is not { Name: "load_skill", IsError: false, Details: { } data })
            return;
        string id = data.GetProperty("skillId").GetString()!;
        _visible.Add((context, id, null));
        foreach (var tool in data.GetProperty("tools").EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString()!;
            _loaded.Add((name, id));
            _visible.Add((context, id, name));
        }
    }

    public string? Denial(ToolContext context, string name, bool proxy)
    {
        if (!proxy)
            return SkillDiscovery.Direct(name) || SkillDiscovery.IsDiscovery(name) ? null : "permission_denied";
        if (!discovery.Mapped(name))
            return "unknown_tool";
        if (!_loaded.Any(entry => entry.Name == name))
            return discovery.CanSee(context, name) ? "skill_not_loaded" : "unknown_tool";
        return _loaded.Any(entry => entry.Name == name && discovery.Authorized(context, name, entry.Skill))
            ? null : "permission_denied";
    }

    internal static string? Target(ToolCallBlock call) =>
        call.Name != "call_tool" ? call.Name :
        call.Arguments.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;

    // Only a plain invariant integer at an integer position. The typed binder still
    // validates exact CLR width, nullability, bounds, object shape and required fields.
    public static JsonElement Normalize(JsonElement arguments, JsonElement schema)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var node = JsonNode.Parse(arguments.GetRawText(), documentOptions:
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 })!;
        ConvertIntegers(node, schema);
        return JsonSerializer.SerializeToElement(node, ToolDescriptor.Json);
    }

    private static void ConvertIntegers(JsonNode? node, JsonElement schema)
    {
        if (node == null)
            return;
        var type = schema.GetProperty("type");
        if (type.ValueKind == JsonValueKind.Array)
            type = type[0];
        switch (type.GetString())
        {
            case "object" when node is JsonObject obj:
                foreach (var property in schema.GetProperty("properties").EnumerateObject())
                    if (obj.TryGetPropertyValue(property.Name, out var child))
                        ConvertIntegers(child, property.Value);
                break;
            case "array" when node is JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    ConvertIntegers(array[i], schema.GetProperty("items"));
                break;
            case "integer" when node.GetValueKind() == JsonValueKind.String:
                var text = node.GetValue<string>();
                if (text.Length is 0 or > 20 || !Int128.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) ||
                    text != number.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    throw new JsonException();
                node.ReplaceWith(number);
                break;
        }
    }

    public static ToolCallBlock Wrap(ToolCallBlock call) =>
        new(call.CallId, "call_tool", JsonSerializer.SerializeToElement(new { name = call.Name, arguments = call.Arguments },
            ToolDescriptor.Json));

    public static string Reject(string code, JsonElement? schema = null) =>
        JsonSerializer.Serialize(new
        {
            code,
            executed = false,
            field = code == "invalid_arguments" ? "arguments" : null,
            expected = schema,
            hint = code switch
            {
                "invalid_arguments" => "Correct arguments to match the declared fields, types and bounds.",
                "skill_not_loaded" => "Load the permitted skill in this run first.",
                _ => "Stop. Check the available skills and permissions."
            }
        });
}
