using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

// One adapter per turn. A session never opts into tools. The fixture can exercise
// one declared function and its correlated result without persisting a signature.
internal sealed class Gemini(ModelOption target, string key, SemaphoreSlim slots,
    Func<HttpMessageHandler> transport, CancellationToken revocation, bool allowFunction = false, bool reviewedRead = false) : IChatClient
{
    internal static string GenerationEndpoint(string model) =>
        $"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse";
    internal const string Lite = "gemini-3.1-flash-lite", Fast = "gemini-3.5-flash-lite";
    internal const string LiteRoute = "v1/gemini/" + Lite, FastRoute = "v1/gemini/" + Fast;
    // A draft-key metadata lookup. Never return upstream content or credentials to the caller.
    internal static async Task<bool> Visible(string model, string secret, Func<HttpMessageHandler> transport,
        CancellationToken token)
    {
        if (model is not (Lite or Fast)) return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://generativelanguage.googleapis.com/v1beta/models/{model}")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.ConnectionClose = true;
            request.Headers.Add("x-goog-api-key", secret);
            using var client = new HttpMessageInvoker(transport());
            token.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                return false;
            await response.Content.LoadIntoBufferAsync(32768, token);
            using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
                new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = data.RootElement;
            return root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("error", out _) &&
                root.TryGetProperty("name", out var name) && name.ValueEquals("models/" + model) &&
                root.TryGetProperty("supportedGenerationMethods", out var methods) &&
                methods.ValueKind == JsonValueKind.Array && methods.EnumerateArray().Any(m => m.ValueEquals("generateContent"));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private sealed record Pending(string Id, string Name, JsonElement Part);
    private Pending? pending;
    private int calls;

    private HttpRequestMessage Request(ChatMessage[] history, AIFunctionDeclaration[] tools, Pending? prior)
    {
        if (target is not ({ Provider: "Google", Model: Lite, Id: LiteRoute } or
            { Provider: "Google", Model: Fast, Id: FastRoute }) || string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException();
        var payload = new Dictionary<string, object>();
        var contents = new List<object>();
        var system = new List<object>();
        var answered = false;
        for (var i = 0; i < history.Length; ++i)
        {
            var message = history[i];
            if (prior != null && i == history.Length - 2)
            {
                var call = message.Contents.Single() as FunctionCallContent;
                var result = history[i + 1].Contents.Single() as FunctionResultContent;
                if (message.Role != ChatRole.Assistant || history[i + 1].Role != ChatRole.Tool ||
                    call?.CallId != prior.Id || call.Name != prior.Name || result?.CallId != prior.Id ||
                    result.Result is not string output || !JsonElement.DeepEquals(
                        prior.Part.GetProperty("functionCall").GetProperty("args"), JsonSerializer.SerializeToElement(call.Arguments)))
                    throw new InvalidDataException();
                contents.Add(new { role = "model", parts = new[] { prior.Part } });
                var function = new Dictionary<string, object> { ["name"] = prior.Name, ["response"] = new { output } };
                if (prior.Part.GetProperty("functionCall").TryGetProperty("id", out _)) function["id"] = prior.Id;
                contents.Add(new { role = "user", parts = new[] { new { functionResponse = function } } });
                answered = true;
                break;
            }
            if (message.Contents.Any(c => c is not TextContent)) throw new InvalidDataException();
            var part = new { text = message.Text };
            if (message.Role == ChatRole.System && contents.Count == 0) system.Add(part);
            else if (message.Role == ChatRole.User || message.Role == ChatRole.Assistant)
                contents.Add(new { role = message.Role == ChatRole.User ? "user" : "model", parts = new[] { part } });
            else throw new InvalidDataException();
        }
        if (contents.Count == 0 || (prior != null && !answered)) throw new InvalidDataException();
        if (system.Count != 0) payload["systemInstruction"] = new { parts = system };
        if (tools.Length != 0 && prior == null)
            payload["tools"] = new[] { new { functionDeclarations = tools.Select(t => new
                { name = t.Name, description = t.Description, parametersJsonSchema = t.JsonSchema }) } };
        payload["contents"] = contents;
        payload["generationConfig"] = new { maxOutputTokens = reviewedRead ? ReviewedReader.MaxTokens : CompletionBudget.Standard.Tokens, candidateCount = 1 };
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (body.Length > (reviewedRead ? ReviewedReader.MaxBytes : 65536) || Encoding.UTF8.GetString(body).Contains(key, StringComparison.Ordinal))
            throw new InvalidDataException();
        var request = new HttpRequestMessage(HttpMethod.Post,
            GenerationEndpoint(target.Model))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body)
        };
        request.Headers.ConnectionClose = true;
        request.Headers.Add("x-goog-api-key", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content.Headers.ContentType = new("application/json");
        return request;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tools = options?.Tools?.Cast<AIFunctionDeclaration>().ToArray() ?? [];
        var prior = Interlocked.Exchange(ref pending, null);
        if (Interlocked.Increment(ref calls) != (prior == null ? 1 : 2) || (!allowFunction && tools.Length != 0))
            throw new InvalidOperationException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revocation);
        var token = stop.Token;
        await slots.WaitAsync(token);
        try
        {
            using var request = Request([.. messages], tools, prior);
            using var client = new HttpMessageInvoker(transport());
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 1048576 ||
                response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                throw new InvalidDataException();
            using var raw = await response.Content.ReadAsStreamAsync(token);
            using var stream = new ProviderClient.BoundedStream(raw);
            var utf8 = new UTF8Encoding(false, true);
            var parser = SseParser.Create(stream, (_, data) => utf8.GetString(data));
            var finished = false;
            var seen = false;
            var tail = "";
            var length = 0;
            var frames = 0;
            UsageDetails? usage = null;
            Pending? proposed = null;
            await foreach (var frame in parser.EnumerateAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (frame.EventType != "message" || ++frames > 4096 || finished) throw new InvalidDataException();
                using var json = JsonDocument.Parse(frame.Data, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
                var chunk = json.RootElement;
                if (chunk.TryGetProperty("error", out _) || !chunk.GetProperty("modelVersion").ValueEquals(target.Model))
                    throw new InvalidDataException();
                var candidate = chunk.GetProperty("candidates").EnumerateArray().Single();
                if (candidate.TryGetProperty("index", out var index) && index.GetInt32() != 0)
                    throw new InvalidDataException();
                if (candidate.TryGetProperty("finishReason", out var reason))
                {
                    if (!reason.ValueEquals("STOP")) throw new InvalidDataException();
                    finished = true;
                }
                if (finished && chunk.TryGetProperty("usageMetadata", out var counts))
                {
                    var input = counts.GetProperty("promptTokenCount").GetInt32();
                    var total = counts.GetProperty("totalTokenCount").GetInt32();
                    var output = counts.GetProperty("candidatesTokenCount").GetInt32();
                    if (output < 0 || input < 0 || total < input || total - input < output) throw new InvalidDataException();
                    usage = new() { InputTokenCount = input, OutputTokenCount = total - input, TotalTokenCount = total };
                }
                if (!candidate.TryGetProperty("content", out var content)) continue;
                if (!content.GetProperty("role").ValueEquals("model")) throw new InvalidDataException();
                if (!content.TryGetProperty("parts", out var parts)) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.EnumerateObject().Any(p => p.Name is not ("text" or "thought" or "thoughtSignature" or "functionCall")))
                        throw new InvalidDataException();
                    if (part.TryGetProperty("functionCall", out var function))
                    {
                        if (prior != null || seen || proposed != null || part.EnumerateObject().Count() != 2 ||
                            part.GetProperty("thoughtSignature").GetString() is not { Length: > 0 and <= 32768 } ||
                            function.EnumerateObject().Any(p => p.Name is not ("name" or "args" or "id")) ||
                            function.GetProperty("args").ValueKind != JsonValueKind.Object ||
                            function.GetProperty("name").GetString() is not string name || !tools.Any(t => t.Name == name))
                            throw new InvalidDataException();
                        var id = function.TryGetProperty("id", out var callId) ? callId.GetString() : Guid.NewGuid().ToString("N");
                        if (id is not { Length: > 0 and <= 128 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || "-_.".Contains(c)) ||
                            Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(function)).Contains(key, StringComparison.Ordinal))
                            throw new InvalidDataException();
                        proposed = new(id, name, part.Clone());
                        continue;
                    }
                    if (part.TryGetProperty("thought", out var thought) && thought.GetBoolean()) continue;
                    var text = part.GetProperty("text").GetString() ?? throw new InvalidDataException();
                    if (text.Length == 0) continue;
                    if (proposed != null || (length += text.Length) > 16384) throw new InvalidDataException();
                    seen |= !string.IsNullOrWhiteSpace(text);
                    tail += text;
                    if (tail.Contains(key, StringComparison.Ordinal)) throw new InvalidDataException();
                    var keep = Math.Min(key.Length - 1, tail.Length);
                    while (keep > 0 && !tail.AsSpan().EndsWith(key.AsSpan(0, keep), StringComparison.Ordinal)) keep--;
                    if (tail.Length > keep && tools.Length == 0)
                    {
                        yield return new(ChatRole.Assistant, tail[..^keep]);
                        tail = tail[^keep..];
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (!finished || (!seen && proposed == null)) throw new InvalidDataException();
            var last = new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.Stop };
            if (proposed != null)
            {
                last.Contents.Add(new FunctionCallContent(proposed.Id, proposed.Name,
                    proposed.Part.GetProperty("functionCall").GetProperty("args").Deserialize<Dictionary<string, object?>>()));
                last.FinishReason = ChatFinishReason.ToolCalls;
                pending = proposed;
            }
            else if (tail.Length != 0) last.Contents.Add(new TextContent(tail));
            if (usage != null) last.Contents.Add(new UsageContent(usage));
            yield return last;
        }
        finally { slots.Release(); }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() => pending = null;
}
