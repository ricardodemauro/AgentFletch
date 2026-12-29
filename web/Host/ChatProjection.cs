using System.Text.Json;

// Web-only Pi subset. Never forward nested raw events, arguments, tool results,
// partial assistant envelopes, provider accounting or error details.
internal static class ChatProjection
{
    public static byte[]? Project(ReadOnlyMemory<byte> record) => Project(record, false);
    public static byte[]? Workspace(ReadOnlyMemory<byte> record) => Project(record, true);

    private static byte[]? Project(ReadOnlyMemory<byte> record, bool workspace)
    {
        using var document = JsonDocument.Parse(record);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString();
        object? output = type switch
        {
            "tool_execution_end" when workspace => new { type }, // refresh authorized receipts only
            "agent_start" or "agent_settled" => new { type },
            "queue_update" => new { type, steering = root.GetProperty("steering"), followUp = root.GetProperty("followUp") },
            "message_update" when root.GetProperty("assistantMessageEvent") is var update &&
                update.GetProperty("type").ValueEquals("text_delta") =>
                new { type, assistantMessageEvent = new { type = "text_delta", delta = update.GetProperty("delta").GetString() } },
            "message_end" when Text(root.GetProperty("message")) is { } message => new { type, message },
            "response" => Response(root),
            _ => null
        };
        return output == null ? null : JsonSerializer.SerializeToUtf8Bytes(output);
    }

    private static object? Text(JsonElement message)
    {
        var role = message.GetProperty("role").GetString();
        if (role != "user" && (role != "assistant" || !message.GetProperty("stopReason").ValueEquals("stop")))
            return null;
        var blocks = message.GetProperty("content").EnumerateArray();
        if (!blocks.All(b => b.GetProperty("type").ValueEquals("text"))) return null;
        return new
        {
            role,
            stopReason = role == "assistant" ? "stop" : null,
            content = blocks.Select(b => new { type = "text", text = b.GetProperty("text").GetString() })
        };
    }

    private static object Response(JsonElement root)
    {
        var command = root.GetProperty("command").GetString();
        var success = root.GetProperty("success").GetBoolean();
        object? data = null;
        if (success && root.TryGetProperty("data", out var value))
            data = command switch
            {
                "get_messages" => new { messages = value.GetProperty("messages").EnumerateArray().Select(Text).OfType<object>() },
                "get_state" => new { isStreaming = value.GetProperty("isStreaming"), pendingMessageCount = value.GetProperty("pendingMessageCount") },
                _ => null
            };
        return new { type = "response", id = root.TryGetProperty("id", out var id) ? id.GetString() : null, command, success, data };
    }
}
