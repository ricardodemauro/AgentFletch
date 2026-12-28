using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;

// Only this test executable supplies a handler. The published app accepts no override.
await WebEntry.Run(args, () => new Offline(Path.Combine(args[0], "dispatches")));

internal sealed class Offline(string log) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var router = request.RequestUri!.Host == "openrouter.ai";
        var endpoint = router ? "https://openrouter.ai/api/v1/chat/completions" : "https://ollama.com/v1/chat/completions";
        var key = router ? "fixture-router-secret" : "fixture-ollama-secret";
        var route = router ? "Router" : "Ollama";
        File.AppendAllText(log, route + Environment.NewLine);
        var bytes = await request.Content!.ReadAsByteArrayAsync(token);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        var messages = root.GetProperty("messages");
        var prompt = messages.EnumerateArray().Last().GetProperty("content").GetString();
        var model = router ? "openai/gpt-oss-120b" : prompt == "Code" ? "kimi-k2.7-code" : "gpt-oss:120b";
        if (request.Method != HttpMethod.Post || request.RequestUri.OriginalString != endpoint ||
            request.Headers.Authorization?.ToString() != "Bearer " + key ||
            !root.GetProperty("model").ValueEquals(model) || !root.GetProperty("stream").GetBoolean() ||
            root.GetProperty("max_completion_tokens").GetInt32() != 1536 || root.TryGetProperty("tools", out _) ||
            Encoding.UTF8.GetString(bytes).Contains("-secret", StringComparison.Ordinal))
            throw new InvalidDataException();
        if (router)
        {
            var provider = root.GetProperty("provider");
            if (!provider.GetProperty("only").EnumerateArray().Single().ValueEquals("coreweave/fp4") ||
                provider.GetProperty("allow_fallbacks").GetBoolean() ||
                root.GetProperty("plugins").EnumerateArray().Count(p => !p.GetProperty("enabled").GetBoolean()) != 4)
                throw new InvalidDataException();
        }
        else if (root.TryGetProperty("provider", out _) || root.TryGetProperty("plugins", out _))
            throw new InvalidDataException();

        var editor = messages[0].GetProperty("content").GetString()!.StartsWith("Edit ", StringComparison.Ordinal);
        var agent = editor ? "Editor" : "Assistant";
        if (prompt == "Hold") await Task.Delay(Timeout.Infinite, token);
        if (prompt == "Denied")
            return new(HttpStatusCode.Unauthorized) { Content = new StringContent(key) };
        if (prompt == "Recall" && (messages.GetArrayLength() != 4 || !messages[1].GetProperty("content").ValueEquals("Plan") ||
            !messages[2].GetProperty("content").ValueEquals("Ollama Assistant ready")))
            throw new InvalidDataException();

        string Frame(object delta, string? finish = null)
        {
            Dictionary<string, object> data = new()
            {
                ["id"] = "fixture-response",
                ["model"] = prompt == "Mismatch" ? "unexpected" : model,
                ["choices"] = new[] { new { index = 0, delta, finish_reason = finish } }
            };
            if (router) data["provider"] = "CoreWeave";
            return $"data: {JsonSerializer.Serialize(data)}\r\n\r\n";
        }
        var body = prompt switch
        {
            "Reflect" => Frame(new { content = key[..8] }) + Frame(new { content = key[8..] }, "stop"),
            "Tools" => Frame(new { tool_calls = new[] { key } }, "stop"),
            "Missing" => Frame(new { content = "incomplete" }, "stop"),
            // A valid reply after a long, unterminated SSE comment would
            // succeed if the parser could bypass the streaming limit.
            "Oversize" => ":" + new string('x', 1024 * 1024 + 1) + "\n\n" + Frame(new { content = "too late" }, "stop"),
            _ => Frame(new { role = "assistant", reasoning = "private-reasoning", content = route + " " }) +
                Frame(new { content = agent + (prompt == "Recall" ? " remembered" : " ready") }, "stop")
        };
        var bytesOnWire = Encoding.UTF8.GetBytes(": keepalive\n\n" + body + (prompt == "Missing" ? "" : "data: [DONE]\n\n"));
        // A non-seekable stream leaves Content-Length unknown.
        var content = new StreamContent(PipeReader.Create(new MemoryStream(bytesOnWire)).AsStream());
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }
}
