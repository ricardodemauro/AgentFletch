using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AgentFletch.ChatFixture;

internal static class Completion
{
    private const string CallId = "call_fixture";
    private const string First = "{\"city\":";
    private const string Last = "\"Lima\"}";
    private static readonly object Usage = new { prompt_tokens = 3, completion_tokens = 2, total_tokens = 5 };

    public static async Task WriteAsync(HttpContext context, Step step, bool stream, CancellationToken token)
    {
        var reply = step.Reply;
        var afterFirstDelta = step.AfterFirstDelta;
        var response = context.Response;
        switch (reply)
        {
            case Reply.RateLimit:
            case Reply.Error:
                response.StatusCode = reply == Reply.RateLimit ? 429 : 500;
                await response.WriteAsJsonAsync(new { error = new { message = "fixture error", type = "fixture" } }, token);
                return;
            case Reply.Delay:
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                break;
            case Reply.Disconnect:
                context.Abort();
                return;
        }

        var tool = reply == Reply.Tool;
        var reason = tool ? "tool_calls" : "stop";
        const string id = "chatcmpl-fixture";
        const long created = 1700000000;
        const string model = ChatServer.Model;
        if (!stream)
        {
            var call = new { id = CallId, type = "function", function = new { name = step.Tool, arguments = First + Last } };
            object message = tool
                ? new { role = "assistant", content = (string?)null, tool_calls = new[] { call } }
                : new { role = "assistant", content = step.FirstText + step.LastText };
            var choice = new { index = 0, message, finish_reason = reason };
            await response.WriteAsJsonAsync(new { id, @object = "chat.completion", created, model, choices = new[] { choice }, usage = Usage }, token);
            return;
        }

        response.ContentType = "text/event-stream";
        async Task ChunkAsync(object? delta, string? finish = null)
        {
            object[] choices = delta is null ? [] : [new { index = 0, delta, finish_reason = finish }];
            var chunk = new { id, @object = "chat.completion.chunk", created, model, choices, usage = delta is null ? Usage : null };
            await response.WriteAsync($"data: {JsonSerializer.Serialize(chunk)}\n\n", token);
            await response.Body.FlushAsync(token);
        }

        await ChunkAsync(new { role = "assistant" });
        if (reply is Reply.Malformed or Reply.Truncated)
            await ChunkAsync(new { content = "partial" });
        if (reply == Reply.Malformed)
        {
            await response.WriteAsync("data: {invalid}\n\n", token);
            return;
        }
        if (reply == Reply.Truncated)
        {
            await response.WriteAsync("data: {\"choices\":[", token);
            return;
        }

        if (tool)
        {
            var start = new { index = 0, id = CallId, type = "function", function = new { name = step.Tool, arguments = First } };
            var end = new { index = 0, function = new { arguments = Last } };
            await ChunkAsync(new { tool_calls = new[] { start } });
            if (afterFirstDelta != null)
                await afterFirstDelta.PauseAsync(token);
            await ChunkAsync(new { tool_calls = new[] { end } });
        }
        else
        {
            await ChunkAsync(new { content = step.FirstText });
            if (afterFirstDelta != null)
                await afterFirstDelta.PauseAsync(token);
            await Task.Delay(step.PauseMs, token);
            await ChunkAsync(new { content = step.LastText });
        }
        await ChunkAsync(new { }, reason);
        await ChunkAsync(null);
        await response.WriteAsync("data: [DONE]\n\n", token);
    }
}
