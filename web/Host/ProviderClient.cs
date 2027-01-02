using System.Net;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

// Text by default. Only host-granted profiles admit fixed tools. No client-supplied URL, headers, routing parameters or tools.
internal sealed class ProviderClient(ModelOption target, string? key, SemaphoreSlim slots,
    Func<HttpMessageHandler> transport, Action<DirectoryUsage>? observe = null, Func<bool>? granted = null, int number = 0, AgentFletch.ThreadSnapshot? checklist = null, bool inspecting = false, ReviewStage? stage = null, Action<CompletionStop>? onStop = null, CompletionBudget? budget = null, bool meteredText = false, CancellationToken revocation = default, string? loopbackDigest = null) : IChatClient
{
    private readonly CompletionBudget _budget = budget ?? CompletionBudget.Standard;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxToolText = 1024;
    private bool Router => target.Provider switch
    {
        "OpenRouter" => true,
        "Ollama" => false,
        _ => throw new InvalidOperationException()
    };

    // Match the acceptance transport's one-dial rule. Keep the platform proxy and TLS policy.
    internal static HttpMessageHandler Transport() => Transport(false);

    internal static HttpMessageHandler Transport(bool loopback)
    {
        var dials = 0;
        return new SocketsHttpHandler
        {
            // Never forward ambient trace IDs, trace state or baggage to the model or inventory endpoint.
            ActivityHeadersPropagator = null,
            AllowAutoRedirect = false,
            UseProxy = !loopback,
            UseCookies = false,
            ConnectCallback = async (context, token) =>
            {
                if (Interlocked.Increment(ref dials) != 1)
                    throw new IOException();
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (loopback)
                    {
                        if (context.DnsEndPoint is not { Host: "127.0.0.1", Port: 11434 }) throw new IOException();
                        await socket.ConnectAsync(IPAddress.Loopback, 11434, token);
                    }
                    else await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
    }

    private HttpRequestMessage Request(IEnumerable<ChatMessage> messages, ChatOptions? options, ToolTurn? turn)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = target.Model,
            ["stream"] = true,
            ["max_completion_tokens"] = _budget.Tokens,
            ["messages"] = messages.Select(message =>
            {
                if (message.Role.Value is not ("user" or "assistant" or "system") ||
                    message.Contents.Any(c => c is not TextContent))
                    throw new InvalidDataException();
                return new { role = message.Role.Value, content = message.Text };
            })
        };
        if (meteredText) payload["stream_options"] = new { include_usage = true };
        if (turn != null)
            turn.Configure(payload, messages, options);
        if (Router)
        {
            payload["provider"] = new { only = new[] { "coreweave/fp4" }, allow_fallbacks = false, require_parameters = true };
            payload["plugins"] = new[] { "web", "file-parser", "response-healing", "context-compression" }
                .Select(id => new { id, enabled = false });
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (body.Length > 65536)
            throw new InvalidDataException();
        var request = new HttpRequestMessage(HttpMethod.Post, loopbackDigest != null ? LoopbackOllama.Chat : Router ?
            "https://openrouter.ai/api/v1/chat/completions" : "https://ollama.com/v1/chat/completions")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body)
        };
        request.Headers.ConnectionClose = true;
        if (loopbackDigest == null) request.Headers.Authorization = new("Bearer", key ?? throw new InvalidOperationException());
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content.Headers.ContentType = new("application/json");
        return request;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The session profile has no default key. Only the per-call middleware supplies one.
        if (loopbackDigest != null)
        {
            if (target.Id is not (LoopbackOllama.Route or LoopbackOllama.LargerRoute) || key != null ||
                !revocation.CanBeCanceled || observe != null) throw new InvalidOperationException();
        }
        else if (key == null) throw new InvalidOperationException();
        using var lifetime = revocation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revocation) : null;
        cancellationToken = lifetime?.Token ?? cancellationToken;
        if (meteredText && (observe == null || options != null || granted == null || number != 1)) throw new InvalidOperationException();
        if (observe == null ? options != null : target.Id != DirectoryProfile.Route || number < 1 || number > (inspecting ? 5 : 2))
            throw new InvalidOperationException();
        await slots.WaitAsync(cancellationToken);
        try
        {
            if (loopbackDigest != null && (await LoopbackOllama.Inventory(cancellationToken))?.Contains(
                new(target.Id, target.Model, loopbackDigest)) != true)
                throw new InvalidDataException();
            using var client = new HttpMessageInvoker(transport());
            var turn = observe == null || meteredText ? null : new ToolTurn(checklist, inspecting, stage);
            using var request = Request(messages, options, turn);
            if (observe != null && granted?.Invoke() != true) throw new InvalidOperationException();
            DirectoryUsage? usage = null;
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var raw = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var stream = new BoundedStream(raw);
            var utf8 = new UTF8Encoding(false, true);
            var parser = SseParser.Create(stream, (_, bytes) => utf8.GetString(bytes));
            string? id = null;
            var finished = false;
            var truncated = false;
            var textSeen = false;
            var sawEmpty = false;
            // A later fragment may turn apparent prose into a tool preamble. Never
            // publish that prose as a Pi delta, history, or authority for the call.
            var held = turn?.HasOffers == true ? new StringBuilder() : null;
            var pending = "";
            await foreach (var frame in parser.EnumerateAsync(cancellationToken))
            {
                if (frame.EventType != "message")
                    throw new InvalidDataException();
                if (frame.Data == "[DONE]" && truncated)
                {
                    // Reasoning alone can consume the allowance. Never complete
                    // a partial tool call or publish held prose as an answer.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (usage != null) observe!(usage);
                    onStop?.Invoke(CompletionStop.Length);
                    throw new InvalidDataException();
                }
                if (frame.Data == "[DONE]" && finished && sawEmpty && !textSeen && turn?.Proposed != true)
                    throw Reject(CompletionStop.EmptyCall);
                if (frame.Data == "[DONE]" && finished && (textSeen || turn?.Proposed == true))
                {
                    if (held != null)
                    {
                        pending = held.ToString();
                        if (key != null && pending.Contains(key, StringComparison.Ordinal))
                            throw new InvalidDataException();
                    }
                    // A proposal can immediately incur another request. Do not
                    // release it before its usage has been validated and saved.
                    if ((meteredText || turn?.Planning == true || turn?.Proposed == true) && usage == null) throw new InvalidDataException();
                    if (usage != null) observe!(usage);
                    var final = turn?.Proposed == true
                        ? new ChatResponseUpdate(ChatRole.Assistant, [turn.Complete(key!)]) { FinishReason = ChatFinishReason.ToolCalls }
                        : new ChatResponseUpdate(ChatRole.Assistant, pending) { FinishReason = ChatFinishReason.Stop };
                    if (usage != null)
                        final.Contents.Add(new UsageContent(new UsageDetails
                        {
                            InputTokenCount = usage.Input,
                            OutputTokenCount = usage.Output,
                            CachedInputTokenCount = usage.Cached,
                            TotalTokenCount = usage.Input + usage.Output
                        }));
                    yield return final;
                    yield break;
                }
                using var document = JsonDocument.Parse(frame.Data, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var chunk = document.RootElement;
                id ??= chunk.GetProperty("id").GetString();
                if (string.IsNullOrWhiteSpace(id) || !chunk.GetProperty("id").ValueEquals(id) ||
                    !chunk.GetProperty("model").ValueEquals(target.Model) || chunk.TryGetProperty("error", out _) ||
                    (Router ? !chunk.GetProperty("provider").ValueEquals("CoreWeave") : chunk.TryGetProperty("provider", out _)))
                    throw new InvalidDataException();
                var choices = chunk.GetProperty("choices");
                if ((meteredText || turn != null) && chunk.TryGetProperty("usage", out var counts) && counts.ValueKind != JsonValueKind.Null)
                {
                    if (usage != null || (!finished && (!choices.EnumerateArray().Single().TryGetProperty("finish_reason", out var end) || end.ValueKind == JsonValueKind.Null)))
                        throw new InvalidDataException();
                    usage = DirectoryUsage.Parse(counts, checked((int)request.Content!.Headers.ContentLength!.Value), _budget);
                }
                if (finished && choices.GetArrayLength() == 0 && chunk.TryGetProperty("usage", out _))
                    continue;
                var choice = choices.EnumerateArray().Single();
                var delta = choice.GetProperty("delta");
                if (finished || choice.GetProperty("index").GetInt32() != 0 || choice.TryGetProperty("error", out _) ||
                    delta.TryGetProperty("function_call", out _) ||
                    delta.TryGetProperty("role", out var role) && !role.ValueEquals("assistant"))
                    throw new InvalidDataException();
                if (delta.TryGetProperty("tool_calls", out var calls))
                {
                    if (calls.ValueKind != JsonValueKind.Array) throw Reject(CompletionStop.MalformedCall);
                    // An empty delta contributes no fragments. Still validate finish and text below.
                    if (calls.GetArrayLength() == 0) sawEmpty = true;
                    else
                    {
                        if (calls.GetArrayLength() != 1) throw Reject(CompletionStop.MultipleCalls);
                        if (turn == null || held == null || number > (turn.Planning ? 5 : inspecting ? 4 : 1) || held.Length > MaxToolText)
                            throw new InvalidDataException();
                        turn.Append(calls[0], key!, Reject);
                    }
                }
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind != JsonValueKind.Null)
                {
                    truncated = reason.ValueEquals("length");
                    if (reason.ValueEquals("tool_calls") && turn?.Proposed != true)
                        throw Reject(CompletionStop.EmptyCall);
                    if (!truncated && !reason.ValueEquals(turn?.Proposed == true ? "tool_calls" : "stop"))
                        throw new InvalidDataException();
                    finished = true;
                }
                if (!delta.TryGetProperty("content", out var content) || content.GetString() is not { Length: > 0 } text)
                    continue;
                if (truncated) continue;
                textSeen |= !string.IsNullOrWhiteSpace(text);
                if (held != null)
                {
                    var limit = turn!.Proposed ? MaxToolText : 16384;
                    if (text.Length > limit - held.Length) throw new InvalidDataException();
                    held.Append(text);
                    continue;
                }
                // Withhold a possible fragmented reflection of the Authorization credential.
                pending += text;
                if (key != null && pending.Contains(key, StringComparison.Ordinal))
                    throw new InvalidDataException();
                var keep = key == null ? 0 : Math.Min(key.Length - 1, pending.Length);
                while (keep > 0 && !pending.AsSpan().EndsWith(key.AsSpan(0, keep), StringComparison.Ordinal))
                    keep--;
                if (pending.Length > keep)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, pending[..^keep]);
                    pending = pending[^keep..];
                }
            }
            throw new InvalidDataException();
        }
        finally { slots.Release(); }
    }

    private InvalidDataException Reject(CompletionStop reason)
    {
        onStop?.Invoke(reason);
        return new InvalidDataException();
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }

    // Limit the source before the SSE parser can buffer an unterminated event.
    internal sealed class BoundedStream(Stream inner) : Stream
    {
        private int remaining = MaxBytes;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var count = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, remaining + 1)], token);
            if ((remaining -= count) < 0)
                throw new InvalidDataException();
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
