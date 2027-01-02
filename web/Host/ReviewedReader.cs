using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentFletch;
using Microsoft.Extensions.AI;

// For a single-file run the host supplies the independent
// approvals. Neither a model name nor an adapter can create or enlarge a read grant.
internal sealed class ReviewedReader : IChatClient
{
    internal const string CloudAdapter = "ollama-cloud-reviewed-v1";
    internal const int MaxTokens = 512;
    internal const int MaxBytes = 16384;
    internal sealed record Destination(string Route, string Model, string Endpoint, bool Functions)
    {
        internal string SessionRoute => Route == CloudAdapter ? SessionProvider.Route : Route;
        internal static Destination For(string route) => route switch
        {
            LoopbackOllama.Route => new(route, LoopbackOllama.Model, LoopbackOllama.Chat, true),
            Gemini.FastRoute => new(route, Gemini.Fast, Gemini.GenerationEndpoint(Gemini.Fast), true),
            Gemini.LiteRoute => new(route, Gemini.Lite, Gemini.GenerationEndpoint(Gemini.Lite), true),
            SessionProvider.Route or CloudAdapter => new(route, SessionProvider.Model,
                "https://ollama.com/v1/chat/completions", route == CloudAdapter),
            _ => throw new NotSupportedException("Unknown reviewed route.")
        };
    }

    // Credential generation changes on every replacement, even for the same tag.
    // Export identifies the live pin, not a user-provided filename or content hash.
    internal sealed record Scope(CancellationToken Owner, string Binding, Guid Export,
        Destination Target, Guid Credential, string System, string Question, string Receipt, Guid? Workspace = null);

    // Construct only after the authenticated owner has confirmed this exact scope.
    internal sealed class Consent(Scope reviewed)
    {
        private int _used;
        internal bool Consume(Scope requested) =>
            reviewed == requested && Interlocked.Exchange(ref _used, 1) == 0;
    }

    private readonly Scope _approved;
    private readonly Func<CancellationToken, ValueTask<Scope?>> _current;
    private readonly Func<CancellationToken, ValueTask<bool>> _inventory;
    private readonly IChatClient _adapter;
    private AIFunctionDeclaration? _tool;
    private int _turn;
    private int _send;
    private string? _call;

    internal ReviewedReader(Scope requested, Consent? consent, Func<CancellationToken, ValueTask<Scope?>> current,
        Func<CancellationToken, ValueTask<bool>> inventory, Func<HttpMessageHandler> transport,
        Func<Func<HttpMessageHandler>, IChatClient> adapter)
    {
        if (consent?.Consume(requested) != true || !requested.Owner.CanBeCanceled || requested.Owner.IsCancellationRequested ||
            requested.Credential == Guid.Empty || requested.Export == Guid.Empty ||
            requested.Target != Destination.For(requested.Target.Route)) throw new UnauthorizedAccessException();
        if (!requested.Target.Functions) throw new NotSupportedException("This adapter cannot use the agent’s tools.");
        _approved = requested;
        _current = current;
        _inventory = inventory;
        _adapter = adapter(() => new Fence(this, transport()));
    }

    internal void Bind(AgentDefinition definition)
    {
        if (definition.Id != _approved.Binding || definition.SystemInstructions != _approved.System ||
            !ReferenceEquals(definition.Model, this) || definition.ToolRegistry.Count != 1 ||
            !definition.ToolRegistry.TryGetValue("read_file", out var reader) ||
            Interlocked.CompareExchange(ref _tool, reader.Declaration, null) != null)
            throw new UnauthorizedAccessException();
    }

    private async ValueTask Check(CancellationToken token, bool inventory = false)
    {
        token.ThrowIfCancellationRequested();
        if (await _current(token) != _approved ||
            inventory && (!await _inventory(token) || await _current(token) != _approved))
            throw new UnauthorizedAccessException();
        _approved.Owner.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
    }

    private sealed class Fence(ReviewedReader owner, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.OriginalString != owner._approved.Target.Endpoint ||
                request.Headers.Host != null || request.Content is not ByteArrayContent content ||
                content.Headers.ContentLength is not (> 0 and <= MaxBytes) || Interlocked.Exchange(ref owner._send, 0) != 1)
                throw new InvalidDataException();
            using (content)
            {
                var data = await content.ReadAsByteArrayAsync(token);
                if (data.Length > MaxBytes) throw new InvalidDataException();
                request.Content = new Body(owner, data);
                request.Content.Headers.ContentType = new("application/json");
                await owner.Check(token); // Before credential headers.
                return await base.SendAsync(request, token);
            }
        }
    }

    private sealed class Body(ReviewedReader owner, byte[] data) : HttpContent
    {
        private int _sent;
        protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            if (Interlocked.Exchange(ref _sent, 1) != 0) throw new InvalidDataException();
            await owner.Check(token, inventory: true);
            await stream.WriteAsync(data, token);
        }
    }

    // Rebuild the exact reviewed conversation. Do not forward extra history, metadata,
    // memory, other tool results or adapter-specific options, even on continuation.
    private ChatMessage[] Project(ChatMessage[] input, int turn)
    {
        if (turn is not (1 or 2) || input.Length != turn * 2 ||
            input[0].Role != ChatRole.System || input[0].Contents is not [TextContent system] ||
            system.Text != _approved.System || input[1].Role != ChatRole.User ||
            input[1].Contents is not [TextContent user] || user.Text != _approved.Question)
            throw new InvalidDataException();
        ChatMessage first = new(ChatRole.System, _approved.System), question = new(ChatRole.User, _approved.Question);
        if (turn == 1) return [first, question];
        if (_call == null || input[2].Role != ChatRole.Assistant ||
            input[2].Contents is not [FunctionCallContent call] || call.CallId != _call || !Permitted(call) ||
            input[3].Role != ChatRole.Tool || input[3].Contents is not [FunctionResultContent { Exception: null } result] ||
            result.CallId != _call || result.Result is not string receipt || receipt != _approved.Receipt)
            throw new InvalidDataException();
        return [first, question,
            new(ChatRole.Assistant, [new FunctionCallContent(_call, "read_file", new Dictionary<string, object?> { ["path"] = "README.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent(_call, _approved.Receipt)])];
    }

    private static bool Permitted(FunctionCallContent call) => call.Name == "read_file" &&
        call.CallId is { Length: > 0 and <= 64 } && call.CallId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        JsonSerializer.Serialize(call.Arguments) == """{"path":"README.md"}""";

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = Interlocked.Increment(ref _turn);
        if (_tool == null || options?.Tools is not [var tool] || !ReferenceEquals(tool, _tool))
            throw new InvalidDataException();
        var input = Project(messages.ToArray(), turn);
        await Check(cancellationToken);
        Interlocked.Exchange(ref _send, 1);
        ChatResponseUpdate? buffered = null;
        await foreach (var item in _adapter.GetStreamingResponseAsync(input, new() { Tools = [_tool] }, cancellationToken))
        {
            if (buffered != null) throw new InvalidDataException();
            buffered = item;
        }
        if (_send != 0 || buffered == null || buffered.Contents.Any(c => c is not (UsageContent or FunctionCallContent or TextContent)))
            throw new InvalidDataException();
        var parts = buffered.Contents.Where(c => c is not UsageContent).ToArray();
        if (turn == 1)
        {
            if (parts is not [FunctionCallContent action] || !Permitted(action)) throw new InvalidDataException();
            _call = action.CallId;
        }
        else if (parts is not [TextContent { Text.Length: > 0 and <= 4096 }]) throw new InvalidDataException();
        await Check(cancellationToken, inventory: true);
        yield return buffered;
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() => _adapter.Dispose();
}
