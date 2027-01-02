using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

// Only the two fixed Ollama destinations. The whole response is validated
// before yielding a single update. Never accumulate or dispatch partial tool calls.
// This client projects the runner's two turns. It never dispatches tools.
internal sealed class ReadTransport(ReadTicket.Review review,
    Func<HttpMessageHandler> transport, string? key = null, SemaphoreSlim? slots = null) : IChatClient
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
        if ((slots == null) != (key == null)) throw new InvalidOperationException();
        if (slots != null) await slots.WaitAsync(cancellationToken);
        ChatResponseUpdate result;
        try { result = await Send(data, turn, cancellationToken); }
        finally { slots?.Release(); }
        cancellationToken.ThrowIfCancellationRequested();
        yield return result;
    }

    private async Task<ChatResponseUpdate> Send(byte[] data, int turn, CancellationToken token)
    {
        var route = key == null ? LoopbackOllama.Route : ReviewedReader.CloudAdapter;
        var target = ReviewedReader.Destination.For(route);
        if (review.Endpoint != target.Endpoint || review.Model.Tag != target.Model ||
            review.Model.HostedRoute != (key == null ? null : route) ||
            key != null && System.Text.Encoding.UTF8.GetString(data).Contains(key, StringComparison.Ordinal))
            throw new InvalidDataException();
        using var client = new HttpClient(transport()) { MaxResponseContentBufferSize = ReviewedReader.MaxBytes };
        using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint) { Content = new ByteArrayContent(data) };
        request.Content.Headers.ContentType = new("application/json");
        if (key != null)
        {
            request.Headers.ConnectionClose = true;
            request.Headers.Authorization = new("Bearer", key);
        }
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token), Strict);
        var output = json.RootElement;
        var update = Parse(output, turn);
        if (key != null)
        {
            var usage = DirectoryUsage.Parse(output.GetProperty("usage"), data.Length, CompletionBudget.ReviewedFile);
            update.Contents.Add(new UsageContent(new UsageDetails
            {
                InputTokenCount = usage.Input,
                OutputTokenCount = usage.Output,
                CachedInputTokenCount = usage.Cached,
                TotalTokenCount = usage.Input + usage.Output
            }));
        }
        return update;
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
        // Ollama's compatibility endpoint may include a separate reasoning
        // string. It never enters assistant history or the second request.
        bool Reasoning(JsonProperty p) => key != null && p.Name == "reasoning" && p.Value.ValueKind == JsonValueKind.String;
        if (turn == 2)
        {
            if (!finish.ValueEquals("stop") || message.EnumerateObject().Any(p => p.Name is not ("role" or "content") && !Reasoning(p)) ||
                message.GetProperty("content").GetString() is not { Length: > 0 and <= 4096 } answer ||
                string.IsNullOrWhiteSpace(answer) || key != null && answer.Contains(key, StringComparison.Ordinal)) throw new InvalidDataException();
            return new(ChatRole.Assistant, answer) { FinishReason = ChatFinishReason.Stop };
        }
        var calls = message.GetProperty("tool_calls");
        if (!finish.ValueEquals("tool_calls") || calls.GetArrayLength() != 1 ||
            message.EnumerateObject().Any(p => p.Name is not ("role" or "tool_calls") && !Reasoning(p) &&
                !(p.Name == "content" && (p.Value.ValueKind == JsonValueKind.Null || p.Value.ValueEquals("")))) ||
            calls[0].EnumerateObject().Any(p => p.Name is not ("id" or "type" or "function") &&
                !(key != null && p.Name == "index" && p.Value.GetInt32() == 0)) || !calls[0].GetProperty("type").ValueEquals("function") ||
            calls[0].GetProperty("id").GetString() is not { Length: > 0 and <= 64 } id ||
            key != null && id.Contains(key, StringComparison.Ordinal) ||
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
