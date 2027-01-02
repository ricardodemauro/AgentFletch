using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

// Fixed loopback only. Inventory and disclosure are checked by ReviewedReader.
// This client projects the runner's two turns. It never dispatches tools.
internal sealed class ReadTransport(ReadTicket.Review review,
    Func<HttpMessageHandler> transport) : IChatClient
{
    private int _turn;
    private string? _call;
    private const string Arguments = """{"path":"README.md"}""";
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 10 };

    private byte[] Project(ChatMessage[] messages, ChatOptions options, int turn)
    {
        var tool = (AIFunctionDeclaration)options.Tools!.Single();
        List<object> input = [new { role = "system", content = messages[0].Text }, new { role = "user", content = messages[1].Text }];
        if (turn == 2)
        {
            var receipt = (string)((FunctionResultContent)messages[3].Contents.Single()).Result!;
            input.Add(new
            {
                role = "assistant",
                tool_calls = new[] { new { id = _call, type = "function",
                function = new { name = tool.Name, arguments = Arguments } } }
            });
            input.Add(new { role = "tool", tool_call_id = _call, content = receipt });
        }
        var tools = new[] { new { type = "function", function = new { name = tool.Name, description = tool.Description, parameters = tool.JsonSchema } } };
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = review.Model.Tag,
            stream = false,
            max_completion_tokens = ReviewedReader.MaxTokens,
            messages = input,
            tools
        });
        return body.Length <= ReviewedReader.MaxBytes ? body : throw new InvalidDataException();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = Interlocked.Increment(ref _turn);
        var data = Project(messages.ToArray(), options!, turn);
        using var client = new HttpClient(transport()) { MaxResponseContentBufferSize = 16384 };
        using var body = new ByteArrayContent(data);
        body.Headers.ContentType = new("application/json");
        using var response = await client.PostAsync(LoopbackOllama.Chat, body, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken), Strict);
        var update = Parse(json.RootElement, turn);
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
