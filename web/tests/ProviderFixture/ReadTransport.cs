using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Files = AgentFletch.Tools.FileSystem;

// Only used while the fixture exclusively owns the numeric Ollama port.
// This client projects the runner's two turns. It never dispatches tools.
internal sealed class ReadTransport(ReadTicket.Review review,
    Func<CancellationToken, ValueTask<bool>> current) : IChatClient
{
    private int _turn;
    private string? _call;
    private const string Arguments = """{"path":"README.md"}""";
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 10 };

    internal async ValueTask<bool> Installed(CancellationToken token) =>
        (await LoopbackOllama.Inventory(token))?.Contains(
            new(LoopbackOllama.Route, review.Model.Tag, review.Model.Digest)) == true;

    private sealed class Body(ReadTransport client, byte[] data) : HttpContent
    {
        private int _sent;
        protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken token)
        {
            // After connection establishment. Headers carry no owner data.
            if (Interlocked.Exchange(ref _sent, 1) != 0 || !await client.VerifyCurrent(token))
                throw new InvalidDataException();
            await stream.WriteAsync(data, token);
        }
    }

    private async ValueTask<bool> VerifyCurrent(CancellationToken ct) =>
        await current(ct) && await Installed(ct) && await current(ct);

    private byte[] Project(ChatMessage[] messages, ChatOptions? options, int turn)
    {
        if (turn is not (1 or 2) || messages.Length != 2 * turn ||
            options?.Tools is not [AIFunctionDeclaration { Name: "read_file" } tool] ||
            messages[0].Role != ChatRole.System || messages[0].Contents is not [TextContent system] ||
            system.Text != review.SystemText || messages[1].Role != ChatRole.User ||
            messages[1].Contents is not [TextContent question] || question.Text != review.Prompt)
            throw new InvalidDataException();

        List<object> input = [new { role = "system", content = system.Text }, new { role = "user", content = question.Text }];
        if (turn == 2)
        {
            if (_call == null || messages[2].Role != ChatRole.Assistant ||
                messages[2].Contents is not [FunctionCallContent { Name: "read_file" } call] ||
                call.CallId != _call || JsonSerializer.Serialize(call.Arguments) != Arguments ||
                messages[3].Role != ChatRole.Tool ||
                messages[3].Contents is not [FunctionResultContent { Result: string receipt, Exception: null } result] ||
                result.CallId != _call || receipt != JsonSerializer.Serialize(new Files.Page(null,
                    [new Files.Line(1, review.Text[..^1])], 1, 1, review.Text.Length, review.Digest), JsonSerializerOptions.Web))
                throw new InvalidDataException();
            input.Add(new
            {
                role = "assistant",
                tool_calls = new[] { new { id = _call, type = "function",
                function = new { name = call.Name, arguments = Arguments } } }
            });
            input.Add(new { role = "tool", tool_call_id = _call, content = receipt });
        }
        var tools = new[] { new { type = "function", function = new { name = tool.Name, description = tool.Description, parameters = tool.JsonSchema } } };
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = review.Model.Tag,
            stream = false,
            max_completion_tokens = 512,
            messages = input,
            tools
        });
        return body.Length <= 16384 ? body : throw new InvalidDataException();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = Interlocked.Increment(ref _turn);
        var data = Project(messages.ToArray(), options, turn);
        using var client = new HttpClient(ProviderClient.Transport(true)) { MaxResponseContentBufferSize = 16384 };
        using var body = new Body(this, data);
        body.Headers.ContentType = new("application/json");
        if (!await current(cancellationToken)) throw new InvalidDataException();
        using var response = await client.PostAsync(LoopbackOllama.Chat, body, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken), Strict);
        var update = Parse(json.RootElement, turn);
        if (!await VerifyCurrent(cancellationToken)) throw new InvalidDataException();
        yield return update;
    }

    private ChatResponseUpdate Parse(JsonElement output, int turn)
    {
        var choices = output.GetProperty("choices");
        if (output.EnumerateObject().Any(p => p.Name is not ("model" or "choices" or "id" or "created" or "object" or "usage" or "system_fingerprint")) ||
            !output.GetProperty("model").ValueEquals(review.Model.Tag) || choices.GetArrayLength() != 1 ||
            choices[0].EnumerateObject().Any(p => p.Name is not ("index" or "message" or "finish_reason" or "logprobs")) ||
            choices[0].GetProperty("index").GetInt32() != 0) throw new InvalidDataException();
        var finish = choices[0].GetProperty("finish_reason");
        var message = choices[0].GetProperty("message");
        if (!message.GetProperty("role").ValueEquals("assistant")) throw new InvalidDataException();
        if (turn == 2)
        {
            if (!finish.ValueEquals("stop") || message.EnumerateObject().Count() != 2 ||
                message.GetProperty("content").GetString() is not { Length: > 0 and <= 4096 } answer ||
                string.IsNullOrWhiteSpace(answer)) throw new InvalidDataException();
            return new(ChatRole.Assistant, answer) { FinishReason = ChatFinishReason.Stop };
        }
        var calls = message.GetProperty("tool_calls");
        if (!finish.ValueEquals("tool_calls") || calls.GetArrayLength() != 1 ||
            message.EnumerateObject().Any(p => p.Name is not ("role" or "tool_calls") &&
                !(p.Name == "content" && (p.Value.ValueKind == JsonValueKind.Null || p.Value.ValueEquals("")))) ||
            calls[0].EnumerateObject().Count() != 3 || !calls[0].GetProperty("type").ValueEquals("function") ||
            calls[0].GetProperty("id").GetString() is not { Length: > 0 and <= 64 } id ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidDataException();
        var function = calls[0].GetProperty("function");
        using var args = JsonDocument.Parse(function.GetProperty("arguments").GetString()!, Strict);
        if (function.EnumerateObject().Count() != 2 || !function.GetProperty("name").ValueEquals("read_file") ||
            args.RootElement.EnumerateObject().Count() != 1 || !args.RootElement.GetProperty("path").ValueEquals(review.File))
            throw new InvalidDataException();
        _call = id;
        return new(ChatRole.Assistant, [new FunctionCallContent(id, "read_file", new Dictionary<string, object?>
            { ["path"] = review.File })])
        { FinishReason = ChatFinishReason.ToolCalls };
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
