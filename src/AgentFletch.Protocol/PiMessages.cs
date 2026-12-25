using System.Text.Json;

namespace AgentFletch.Protocol;

/// <summary>Public identity shared by all live and historical assistant messages.
/// Supply either the fixed backend identity or the actual public router identity
/// and model alias. The adapter cannot attribute individual requests to backends.</summary>
public sealed record PiModel(string Api, string Provider, string Model);

internal sealed record Usage(long Input, long Output, long TotalTokens)
{
    public int CacheRead => 0;
    public int CacheWrite => 0;
    public static Usage From(TokenUsage? usage) =>
        new(usage?.InputTokens ?? 0, usage?.OutputTokens ?? 0, usage?.TotalTokens ?? 0);
    public object Cost => new { input = 0, output = 0, cacheRead = 0, cacheWrite = 0, total = 0 };
}

internal sealed record Assistant(long Timestamp, string Api, string Provider, string Model,
    object[] Content, Usage Usage, string StopReason, string? ErrorMessage)
{
    public string Role => "assistant";
}

internal sealed record ToolResult(long Timestamp, string ToolCallId, string ToolName,
    object[] Content, JsonElement? Details, bool IsError)
{
    public string Role => "toolResult";
}

internal static class PiMessages
{
    public static object Block(MessageBlock block) => block switch
    {
        TextBlock text => new { type = "text", text.Text },
        ToolCallBlock call => new { type = "toolCall", id = call.CallId, call.Name, call.Arguments },
        _ => throw new InvalidDataException()
    };

    public static Assistant Create(PiModel model, long timestamp, object[] content, Usage usage,
        string reason, string? error = null) =>
        new(timestamp, model.Api, model.Provider, model.Model, content, usage, reason, error);

    // Recovery can commit several results in one row. Each wire result
    // has exactly one toolCallId, including interrupted and rejected calls.
    public static int MessageCount(AgentMessage message) =>
        message.Role == MessageRole.Tool ? message.Content.Length : 1;

    public static IEnumerable<object> Map(PiModel model, AgentMessage message, TokenUsage? usage = null)
    {
        var timestamp = message.CreatedUtc.ToUnixTimeMilliseconds();
        if (message.Role == MessageRole.Tool)
        {
            foreach (ToolResultBlock result in message.Content)
                yield return new ToolResult(timestamp, result.CallId, result.Name,
                    [new { type = "text", result.Text }], result.Details, result.IsError);
            yield break;
        }

        yield return message.Role switch
        {
            MessageRole.User => new { role = "user", timestamp, content = message.Content.Select(Block) },
            MessageRole.Assistant => Create(model, timestamp, [.. message.Content.Select(Block)],
                Usage.From(usage), message.Content.Any(b => b is ToolCallBlock) ? "toolUse" : "stop"),
            _ => throw new InvalidDataException()
        };
    }
}
