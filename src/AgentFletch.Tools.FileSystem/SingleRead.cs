using Microsoft.Extensions.AI;
using Microsoft.Win32.SafeHandles;

namespace AgentFletch.Tools.FileSystem;

// The paired host pins one exact file after local approval. No directory grant.
internal sealed class SingleRead : IDisposable
{
    internal const string Profile = "single-read-v1";
    internal const string OwnerProfile = "owner-read-once-v1";
    private const string FileName = "README.md";
    internal sealed record Model(string Tag, string? Digest, Guid Generation)
    {
        // Hosted adapters have a fixed route identity rather than a local inventory digest.
        internal string? HostedRoute { get; init; }
    }
    internal sealed record Review(AgentRevision Agent, Model Destination, string Question, string FileDigest);
    private readonly SafeFileHandle _file;
    private readonly string _root;
    private readonly string _path;
    private readonly CancellationToken _session;
    internal Review Pending { get; }
    private readonly TimeProvider _clock;
    private readonly long _started;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private int _used;

    // The fixture supplies a known digest. The owner workflow captures it from
    // the held descriptor before a separate, exact transmission decision.
    internal static SingleRead Preview(string root, AgentRevision row, Model model, string question, CancellationToken session) =>
        new(root, new(row, model, question, ""), session, TimeProvider.System, true);

    internal string PreviewText => System.Text.Encoding.ASCII.GetString(Bytes());

    internal SingleRead(string root, Review review, CancellationToken session, TimeProvider clock)
        : this(root, review, session, clock, false) { }

    private SingleRead(string root, Review review, CancellationToken session, TimeProvider clock, bool capture)
    {
        static bool Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
        if (!OperatingSystem.IsLinux() || !session.CanBeCanceled || session.IsCancellationRequested ||
            review.Agent is not { Archived: false, ReadScope: { Alias: "manual" or "guide" or "notice", Readers: ["read_file"], Skills: [] } } ||
            (capture ? Path.GetFileName(root) != review.Agent.ReadScope.Alias : review.Agent.ReadScope.Alias != "manual") ||
            review.Agent.ProfileId != (capture ? OwnerProfile : Profile) ||
            review.Destination.Generation == Guid.Empty || string.IsNullOrWhiteSpace(review.Destination.Tag) ||
            (review.Destination.HostedRoute == null
                ? review.Destination.Digest == null || !Digest(review.Destination.Digest)
                : review.Destination.Digest != null || string.IsNullOrWhiteSpace(review.Destination.HostedRoute)) || !capture && !Digest(review.FileDigest) ||
            string.IsNullOrWhiteSpace(review.Question) || review.Question.Length > 512 ||
            root != AgentWorkspace.Normalize(root) || root == "/" || root.Split('/')[1] is "proc" or "sys" or "dev")
            throw new InvalidOperationException("Review unavailable.");
        Pending = review with { };
        _clock = clock;
        _started = clock.GetTimestamp();
        _session = session;
        _root = root;
        _path = Path.Join(root, FileName);
        Linux.PrivateRoot(root);
        if (Linux.Inspect(_path) is not { IsDirectory: false, Replaceable: true }) throw new Rejected("denied");
        _file = Linux.OpenPrivate(_path);
        try
        {
            var bytes = Bytes(capture);
            if (capture) Pending = review with { FileDigest = Document.Hash(bytes) };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose() => _file.Dispose();

    private byte[] Bytes(bool capture = false)
    {
        int Size() => Linux.PrivateSize(_file, _path, Linux.PrivateRoot(_root));
        var bytes = new byte[Size()];
        if (RandomAccess.Read(_file, bytes, 0) != bytes.Length || Size() != bytes.Length ||
            !capture && Document.Hash(bytes) != Pending.FileDigest || bytes[^1] != (byte)'\n' || bytes.Length == 1 ||
            bytes.AsSpan(..^1).IndexOfAnyExceptInRange((byte)32, (byte)126) >= 0)
            throw new Rejected("denied");
        return bytes;
    }

    private bool Valid()
    {
        try { _ = Bytes(); return true; }
        catch (Exception e) when (e is IOException or Rejected or ObjectDisposedException or UnauthorizedAccessException)
        { return false; }
    }

    private sealed record Input(string Path);
    private sealed class Reader(SingleRead grant, Guid thread, Func<bool> live) : ITool<Input, Page>
    {
        public string Name => "read_file";
        public string Description => "Read the approved README.md once. Use exactly README.md.";
        internal ToolContext? Used;
        public ValueTask<Page> ExecuteAsync(Input input, ToolContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (context.ThreadId != thread || input.Path != FileName || !live() ||
                Interlocked.CompareExchange(ref Used, context, null) != null)
                throw new UnauthorizedAccessException();
            var bytes = grant.Bytes();
            var text = Scope.Utf8.GetString(bytes);
            if (!live()) throw new UnauthorizedAccessException();
            return new(new Page(null, [new Line(1, text[..^1])], 1, 1, bytes.Length, grant.Pending.FileDigest));
        }
    }

    // The fixture also checks this after the socket connects, before writing any body.
    internal async ValueTask<bool> CurrentAsync(IAgentRevisionStore revisions, CancellationToken token) =>
        (await revisions.CurrentAgentAsync(Pending.Agent.Id, token))?.Binding == Pending.Agent.Binding &&
        Valid() && !_session.IsCancellationRequested && !token.IsCancellationRequested &&
        _clock.GetElapsedTime(_started) < Window;

    // Approval belongs to this live pin, never to a serializable digest alone.
    // Only scripted clients or the isolated test receiver. A transport must additionally
    // check the same grant immediately before handing off any request.
    internal async Task<RunResult> RunAsync(IAgentStore store, CancellationToken session,
        Review approved, Func<(Model Model, IChatClient Client)?> current, CancellationToken token,
        Func<ModelContext, CancellationToken, ValueTask<Model?>> verifyInventory, Action<AgentDefinition>? bind = null)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0 || session != _session || !ReferenceEquals(approved, Pending) ||
            store is not IAgentRevisionStore revisions || !store.OwnsRevisions(revisions))
            throw new InvalidOperationException("Review unavailable.");

        var remaining = Window - _clock.GetElapsedTime(_started);
        if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Review expired.");
        using var expiry = new CancellationTokenSource(remaining, _clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(session, token, expiry.Token);
        var stop = lifetime.Token;
        stop.ThrowIfCancellationRequested();
        var row = Pending.Agent;
        if (current() is not { } route || route.Model != Pending.Destination)
            throw new InvalidOperationException("Model unavailable.");
        bool Live() => current() is { } active && active.Model == route.Model &&
            ReferenceEquals(active.Client, route.Client) && !stop.IsCancellationRequested && _clock.GetElapsedTime(_started) < Window;
        async ValueTask<bool> Current(CancellationToken ct) =>
            await CurrentAsync(revisions, ct) && Live();

        if (!await Current(stop))
            throw new InvalidOperationException("Review unavailable.");
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(row.Binding, stop);
        var reader = new Reader(this, thread.Id, Live);
        Guid? run = null;

        async ValueTask Check(ModelContext context, ModelNext next, CancellationToken ct)
        {
            var turn = context.Run;
            if (turn.ThreadId != thread.Id || turn.Input != Pending.Question || turn.IsHostInitiated ||
                turn.ContinuationOf != null || turn.DeliveryId != null) return;
            var state = await store.ReadAsync(thread.Id, ct);
            if (state.Runs is not [{ Id: var id }] || id != turn.RunId || state.PendingInputs.Length != 0) return;
            if (context.CallNumber == 1 && run == null && state.Invocations.IsEmpty) run = id;
            else if (context.CallNumber != 2 || run != id ||
                state.Invocations is not [
                {
                    Status: InvocationStatus.Succeeded, RunId: var owner,
                    Call: { Name: "read_file", CallId: var call }, Result: { IsError: false, CallId: var result }
                }] ||
                owner != id || result != call || reader.Used != new ToolContext(thread.Id, id, call)) return;
            if (Live() && await verifyInventory(context, ct) == route.Model && Live()) next();
        }

        var agent = new AgentDefinition(row.Binding, row.Instructions, route.Client, [reader],
            limits: new(maxModelCalls: 2, maxToolCalls: 1, maxQueuedInputs: 0, timeout: TimeSpan.FromSeconds(90),
                maxInputChars: 512, maxResponseChars: 4096, maxContextBytes: 16384),
            allowTool: (ctx, call) => ctx.RunId == run && ctx.ThreadId == thread.Id && Live() &&
                call.Name == reader.Name && call.Arguments.TryGetProperty("path", out var path) &&
                path.ValueKind == System.Text.Json.JsonValueKind.String && path.ValueEquals(FileName),
            middleware: new(model: [Check]))
        {
            RevisionStore = revisions,
            RevisionAuthorized = Current,
            Identity = new(row.Id.ToString("N"), row.Name)
        };
        var registration = new AgentRegistration(agent) { PinnedReadScope = true };
        var definition = new AgentRegistry([registration]).Get(row.Binding).Definition;
        bind?.Invoke(definition);
        return await runner.RunAsync(definition, thread.Id, Pending.Question, stop);
    }
}
