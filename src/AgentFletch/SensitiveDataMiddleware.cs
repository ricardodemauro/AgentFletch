using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Opt-in rejection policy on core chat and native call boundaries.
/// The detector is trusted local code. It must never log its input.</summary>
public sealed class SensitiveDataMiddleware(Func<string, bool> containsSensitive)
{
    internal sealed class Blocked : Exception;

    private readonly Func<string, bool> _detect = containsSensitive ?? throw new ArgumentNullException(nameof(containsSensitive));

    internal bool Allowed(string input)
    {
        try { return !_detect(input); }
        catch { return false; }
    }

    private bool Safe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().All(p => Allowed(p.Name) && Safe(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().All(Safe),
        JsonValueKind.String => Allowed(value.GetString()!),
        _ => true
    };

    internal bool Allowed(ToolCallBlock call) => Allowed(call.CallId) && Allowed(call.Name) &&
        Allowed(call.Arguments.GetRawText()) && Safe(call.Arguments);

    internal bool Allowed(ToolResultBlock result) => Allowed(result.Text) &&
        (result.Details is not { } details || Safe(details));

    internal bool Allowed(AgentDefinition agent, IEnumerable<ChatMessage> context)
    {
        if (!Allowed(agent.Identity.Id) || !Allowed(agent.Identity.DisplayName)) return false;
        foreach (var tool in agent.Declarations)
            if (!Allowed(tool.Name) || !Allowed(tool.Description) || !Allowed(tool.JsonSchema.GetRawText()) ||
                !Safe(tool.JsonSchema)) return false;
        foreach (var content in context.SelectMany(m => m.Contents))
        {
            bool safe = content switch
            {
                TextContent text => Allowed(text.Text),
                FunctionCallContent call => Allowed(call.CallId) && Allowed(call.Name) &&
                    Safe(JsonSerializer.SerializeToElement(call.Arguments)),
                FunctionResultContent { Result: string result } item => Allowed(item.CallId) && SafeResult(result),
                _ => false
            };
            if (!safe) return false;
        }
        return true;
    }

    private bool SafeResult(string result)
    {
        if (!Allowed(result)) return false;
        try { return Safe(JsonElement.Parse(result)); }
        catch (JsonException) { return !result.TrimStart().StartsWith('{'); }
    }
}
