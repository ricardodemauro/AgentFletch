using System.Text.Json;

namespace AgentFletch.Protocol;

/// <summary>Public identifiers supplied by the host for this agent and its history.</summary>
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

    public static object Map(PiModel model, AgentMessage message, TokenUsage? usage = null)
    {
        var timestamp = message.CreatedUtc.ToUnixTimeMilliseconds();
        return message.Role switch
        {
            MessageRole.User => new { role = "user", timestamp, content = message.Content.Select(Block) },
            MessageRole.Assistant => Create(model, timestamp, [.. message.Content.Select(Block)],
                Usage.From(usage), message.Content.Any(b => b is ToolCallBlock) ? "toolUse" : "stop"),
            MessageRole.Tool when message.Content is [ToolResultBlock result] =>
                new ToolResult(timestamp, result.CallId, result.Name, [new { type = "text", result.Text }],
                    result.Details, result.IsError),
            _ => throw new InvalidDataException()
        };
    }
}
