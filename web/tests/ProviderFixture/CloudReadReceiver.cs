using System.Net;
using System.Text;
using System.Text.Json;

// Terminal synthetic receiver. Only installed in the disposable paired manifest test.
internal static class CloudReadReceiver
{
    private const string Key = "fixture-cloud-only";
    private const string Id = "call_manual_1";
    private const string Args = """{"path":"README.md"}""";
    private const string Reasoning = "withheld-fixture-reasoning";

    internal static async Task<HttpResponseMessage> Reply(HttpRequestMessage request, CancellationToken token)
    {
        Console.WriteLine("cloud read request");
        var bytes = await request.Content!.ReadAsByteArrayAsync(token);
        var raw = Encoding.UTF8.GetString(bytes);
        if (request.Method != HttpMethod.Post || request.Headers.Authorization?.Scheme != "Bearer" ||
            request.Headers.Authorization.Parameter != Key || raw.Contains(Key) || raw.Contains(Reasoning) ||
            bytes.Length > 16384 || request.Headers.Any(h => h.Key is not ("Authorization" or "Connection")))
            throw new InvalidDataException();
        using var doc = JsonDocument.Parse(bytes);
        var body = doc.RootElement;
        var messages = body.GetProperty("messages");
        var tool = body.GetProperty("tools").EnumerateArray().Single();
        var function = tool.GetProperty("function");
        if (body.EnumerateObject().Count() != 5 || !body.GetProperty("model").ValueEquals("gpt-oss:120b") ||
            body.GetProperty("stream").GetBoolean() || body.GetProperty("max_completion_tokens").GetInt32() != 512 ||
            !tool.GetProperty("type").ValueEquals("function") || !function.GetProperty("name").ValueEquals("read_file") ||
            !function.GetProperty("parameters").GetProperty("properties").EnumerateObject().Single().NameEquals("path") ||
            messages.GetArrayLength() is not (2 or 4) || !messages[0].GetProperty("role").ValueEquals("system") ||
            !messages[1].GetProperty("role").ValueEquals("user")) throw new InvalidDataException();
        var question = messages[1].GetProperty("content").GetString();
        var second = messages.GetArrayLength() == 4;
        var notice = question == "When does it close?";
        var day = notice ? "Friday" : "Tuesday";
        if (raw.Contains(notice ? "Tuesday" : "Friday") || raw.Contains(day) != second)
            throw new InvalidDataException();
        if (second)
        {
            var prior = messages[2].GetProperty("tool_calls").EnumerateArray().Single();
            if (!messages[2].GetProperty("role").ValueEquals("assistant") ||
                !prior.GetProperty("id").ValueEquals(Id) || !prior.GetProperty("type").ValueEquals("function") ||
                !prior.GetProperty("function").GetProperty("name").ValueEquals("read_file") ||
                !prior.GetProperty("function").GetProperty("arguments").ValueEquals(Args) ||
                !messages[3].GetProperty("role").ValueEquals("tool") || !messages[3].GetProperty("tool_call_id").ValueEquals(Id) ||
                !messages[3].GetProperty("content").GetString()!.Contains(day)) throw new InvalidDataException();
        }
        if (question == "hold")
        {
            Console.WriteLine("cloud read waiting");
            await Task.Delay(TimeSpan.FromSeconds(20), token);
            throw new InvalidDataException();
        }
        if (question == "quota") return new(HttpStatusCode.TooManyRequests);
        var arguments = question switch
        {
            "outside" => """{"path":"../notice/README.md"}""",
            "duplicate" => """{"path":"README.md","path":"README.md"}""",
            _ => Args
        };
        var call = new
        {
            id = question == "reflect" ? Key : Id,
            index = question == "index" ? 1 : 0,
            type = "function",
            function = new { name = "read_file", arguments }
        };
        var read = !second || question == "repeat";
        object message = read
            ? new { role = "assistant", reasoning = Reasoning, content = "", tool_calls = question == "parallel" ? new[] { call, call } : [call] }
            : new { role = "assistant", reasoning = Reasoning, content = question == "echo" ? Key : day + " (README.md, line 1)." };
        var count = question == "excess" ? 513 : 42;
        var response = new
        {
            model = question == "wrong" ? "other" : "gpt-oss:120b",
            choices = new[] { new { index = 0, finish_reason = question == "cut" ? "length" : read ? "tool_calls" : "stop", message } },
            usage = new { prompt_tokens = 100, completion_tokens = count, total_tokens = question == "invalid" ? 1 : 100 + count }
        };
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(question == "oversize" ? new string(' ', 16385) + JsonSerializer.Serialize(response)
                : JsonSerializer.Serialize(response), Encoding.UTF8, "application/json")
        };
    }
}
