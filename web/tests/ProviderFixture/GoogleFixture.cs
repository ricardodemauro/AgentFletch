using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using System.Text.Json;

internal sealed class GoogleFixture(string? log = null) : HttpMessageHandler
{
    private const string Secret = "synthetic-google-secret";
    private const string Signature = "YWJj";
    private const string Model = Gemini.Fast;
    private static readonly ModelOption Option = new(Gemini.FastRoute, "Google", Model, "Fast", true);
    private static readonly ChatOptions Tools = new() { Tools = [AIFunctionFactory.Create(() => "Friday", "weekday")] };

    private static void CheckThat(bool value)
    {
        if (!value) throw new InvalidOperationException("Google contract mismatch.");
    }

    internal static async Task Check()
    {
        using var slots = new SemaphoreSlim(1);
        using var stop = new CancellationTokenSource();
        Gemini Client(bool functions = false) => new(Option, Secret, slots, () => new GoogleFixture(), stop.Token, functions);
        var question = new ChatMessage(ChatRole.User, "call");
        using var adapter = Client(true);
        var answer = await adapter.GetResponseAsync([question], Tools);
        var call = (FunctionCallContent)answer.Messages.Single().Contents.Single();
        CheckThat(call.CallId == "f1" && call.Name == "weekday" && call.Arguments?.Count == 0);
        ChatMessage Result(string id) => new(ChatRole.Tool, [new FunctionResultContent(id, "Friday")]);
        var end = await adapter.GetResponseAsync([question, answer.Messages.Single(), Result("f1")], Tools);
        CheckThat(end.Text == "Friday" && end.Usage?.OutputTokenCount == 7);
        using var mismatch = Client(true);
        var first = await mismatch.GetResponseAsync([question], Tools);
        await Refuse(mismatch, [question, first.Messages.Single(), Result("wrong")], Tools);
        foreach (var prompt in new[] { "call", "partial", "quota", "auth", "redirect", "invalid", "wrong", "leak", "blocked", "duplicate" })
            await Refuse(Client(), [new ChatMessage(ChatRole.User, prompt)], null);
        using var cancelled = Client();
        var wait = cancelled.GetResponseAsync([new ChatMessage(ChatRole.User, "wait")]);
        stop.Cancel();
        try { await wait; throw new InvalidOperationException(); }
        catch (OperationCanceledException) { }
        CheckThat(slots.CurrentCount == 1);
    }

    private static async Task Refuse(Gemini client, ChatMessage[] input, ChatOptions? options)
    {
        var output = "";
        try
        {
            await foreach (var item in client.GetStreamingResponseAsync(input, options))
            {
                CheckThat(!item.Contents.OfType<FunctionCallContent>().Any());
                output += item.Text;
            }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        {
            CheckThat(!output.Contains(Secret, StringComparison.Ordinal));
            return;
        }
        throw new InvalidOperationException("Unexpected acceptance");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var model = request.RequestUri!.AbsolutePath.Contains(Gemini.Lite, StringComparison.Ordinal) ? Gemini.Lite : Model;
        if (request.Method == HttpMethod.Get)
        {
            CheckThat(log != null && request.RequestUri.OriginalString ==
                $"https://generativelanguage.googleapis.com/v1beta/models/{model}" &&
                request.Content == null && request.Headers.Authorization == null &&
                request.Headers.All(h => h.Key is "Connection" or "x-goog-api-key"));
            var key = request.Headers.GetValues("x-goog-api-key").Single();
            File.AppendAllText(log + ".metadata", model + "\n");
            if (key == "synthetic-google-redirect") return new(HttpStatusCode.Redirect);
            if (key == "synthetic-google-denied") return new(HttpStatusCode.Forbidden);
            if (key == "synthetic-google-offline") throw new HttpRequestException("private-sentinel");
            var payload = key switch
            {
                Secret or "synthetic-google-second" => JsonSerializer.Serialize(new
                {
                    name = "models/" + model,
                    supportedGenerationMethods = new[] { "generateContent" },
                    description = "private-sentinel"
                }),
                "synthetic-google-oversized" => new string(' ', 33000),
                "synthetic-google-wrong" => JsonSerializer.Serialize(new
                {
                    name = "models/other",
                    supportedGenerationMethods = new[] { "generateContent" }
                }),
                _ => "{}"
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
        CheckThat(request.RequestUri.OriginalString == $"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse" &&
            request.Method == HttpMethod.Post && request.Headers.Authorization == null &&
            request.Headers.GetValues("x-goog-api-key").Single() == Secret);
        var body = await request.Content!.ReadAsStringAsync(token);
        CheckThat(!body.Contains(Secret, StringComparison.Ordinal));
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        CheckThat(root.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() == 1536);
        var turns = root.GetProperty("contents");
        var last = turns.EnumerateArray().Last().GetProperty("parts")[0];
        var prompt = last.TryGetProperty("text", out var message) ? message.GetString() : "result";
        if (log != null)
        {
            File.AppendAllText(log, model + Environment.NewLine);
            CheckThat(!root.TryGetProperty("tools", out _) && root.TryGetProperty("systemInstruction", out _));
            if (prompt == "second") CheckThat(turns.GetArrayLength() == 3 && turns[1].GetProperty("role").ValueEquals("model"));
            if (prompt == "saved") CheckThat(body.Contains("Cedar guide", StringComparison.Ordinal));
        }
        if (prompt == "wait") await Task.Delay(Timeout.Infinite, token);
        if (prompt is "auth" or "quota" or "redirect") return new((HttpStatusCode)(prompt == "auth" ? 401 : prompt == "quota" ? 429 : 302))
        { Content = new StringContent(Secret) };
        if (prompt == "result")
        {
            var response = last.GetProperty("functionResponse");
            CheckThat(response.GetProperty("name").ValueEquals("weekday") && response.GetProperty("id").ValueEquals("f1") &&
                response.GetProperty("response").GetProperty("output").ValueEquals("Friday") &&
                turns[1].GetProperty("parts")[0].GetProperty("thoughtSignature").ValueEquals(Signature));
        }
        if (root.TryGetProperty("tools", out var tools))
            CheckThat(tools[0].GetProperty("functionDeclarations")[0].GetProperty("name").ValueEquals("weekday"));
        string Frame(object part, bool finish = false)
        {
            var candidate = new Dictionary<string, object> { ["content"] = new { role = "model", parts = new[] { part } } };
            if (finish) candidate["finishReason"] = prompt == "blocked" ? "SAFETY" : "STOP";
            return "data: " + JsonSerializer.Serialize(new
            {
                modelVersion = prompt == "wrong" ? "other" : model,
                candidates = new[] { candidate },
                usageMetadata = new { promptTokenCount = 5, candidatesTokenCount = 4, thoughtsTokenCount = 3, totalTokenCount = 12 }
            }) + "\n\n";
        }
        var text = prompt switch
        {
            "partial" => Frame(new { text = "Incomplete" }),
            "invalid" => "data: {\n\n",
            "duplicate" => "data: {\"error\":0,\"error\":1}\n\n",
            "leak" => Frame(new { text = Secret[..8] }) + Frame(new { text = Secret[8..] }, true),
            "call" => Frame(new { functionCall = new { id = "f1", name = "weekday", args = new { } }, thoughtSignature = Signature }, true),
            "result" => Frame(new { text = "Friday" }, true),
            _ => Frame(new { thought = true, text = "private-reasoning" }) + Frame(new { text = "Gemini " }) + Frame(new { text = "ready" }, true)
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
    }
}
