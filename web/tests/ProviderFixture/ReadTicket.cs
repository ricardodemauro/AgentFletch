using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

// Test-only. The authenticated session and pinned file stay server-side.
// Only a paired, explicitly consenting owner can exchange this exact review.
internal sealed class ReadTicket : IDisposable
{
    internal const string FileText = "The demo opens on Tuesday.\n";
    internal const string Instructions = "Read README.md once. Cite the source.";
    internal const string Question = "When does the demo open?";
    internal sealed record Review(Guid Nonce, string Binding, long Revision, string SystemText, string Prompt,
        SingleRead.Model Model, string File, string Text, string Digest, DateTimeOffset ExpiresUtc,
        string Disclosure);

    private readonly Owner _owner;
    private readonly SessionProvider _settings;
    private readonly SqliteAgentStore _store;
    private readonly CancellationToken _session;
    private readonly CancellationToken _lease;
    private readonly SingleRead _pin;
    private readonly ReviewedReader.Scope _review;
    private int _used;
    internal CancellationToken Lease => _lease;
    internal Review Pending { get; }

    internal ReadTicket(Owner owner, HttpContext request, SessionProvider settings, SqliteAgentStore store,
        AgentRevision row, string root, TimeProvider clock, DateTimeOffset? expiresUtc = null)
    {
        if (!owner.MutationAllowed(request.Request) || !owner.Authorized(request, out _session) ||
            settings.Eligible(_session, out _) is not { } generation ||
            settings.LocalSelection(generation, _session) is not { Model: LoopbackOllama.Model } installed ||
            row.Instructions != Instructions || row.Name != "Verifier")
            throw new UnauthorizedAccessException();
        _owner = owner;
        _settings = settings;
        _store = store;
        _lease = settings.Grant(generation, _session);
        var model = new SingleRead.Model(installed.Model, installed.Digest, generation);
        var digest = Document.Hash(System.Text.Encoding.UTF8.GetBytes(FileText));
        Pending = new(Guid.NewGuid(), row.Binding, row.Revision, new AgentIdentity(row.Id.ToString("N"), row.Name).Compose(Instructions),
            Question, model, "README.md", FileText, digest, expiresUtc ?? clock.GetUtcNow().AddSeconds(120),
            "One run before expiry. Up to 90 seconds and two requests of 16 KiB and 512 completion tokens each. " +
            "Check /api/tags and send the displayed system text, question, model tag and read_file schema to 127.0.0.1:11434. " +
            "After one read, send the call, file line, size and digest there too. The daemon could forward data. " +
            "Only approve with cloud disabled and external egress blocked. History retains the result.");
        _review = new(_session, row.Binding, Pending.Nonce, ReviewedReader.Destination.For(LoopbackOllama.Route),
            generation, Pending.SystemText, Question, Receipt(FileText, digest));
        _pin = new(root, new(row, model, Question, digest), _session, clock);
    }

    internal async Task<RunResult> Approve(HttpContext request, Review exact, bool consent,
        Conversations? history = null, CancellationToken cancel = default)
    {
        if (!consent || exact != Pending || !_owner.MutationAllowed(request.Request) ||
            !_owner.Authorized(request, out var session) || session != _session ||
            !Active() || Interlocked.Exchange(ref _used, 1) != 0)
            throw new UnauthorizedAccessException();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lease, request.RequestAborted, cancel);
        var scope = new ReviewedReader.Scope(session, Pending.Binding, Pending.Nonce,
            ReviewedReader.Destination.For(LoopbackOllama.Route), Pending.Model.Generation, Pending.SystemText,
            Pending.Prompt, Receipt(Pending.Text, Pending.Digest));
        using var client = new ReviewedReader(scope, new ReviewedReader.Consent(_review),
            async ct => await Current(ct) ? _review : null,
            Installed, () => ProviderClient.Transport(true), transport => new ReadTransport(Pending, transport));
        return await _pin.RunAsync(_store, session, _pin.Pending,
            () => Active() ? (Pending.Model, client) : null, stop.Token, Verify, client.Bind);

        async ValueTask<bool> Installed(CancellationToken ct) =>
            (await LoopbackOllama.Inventory(ct))?.Contains(
                new(LoopbackOllama.Route, Pending.Model.Tag, Pending.Model.Digest!)) == true;

        bool Active() => !_lease.IsCancellationRequested && !_session.IsCancellationRequested &&
            _settings.LocalSelection(Pending.Model.Generation, _session) is { } local &&
            local.Model == Pending.Model.Tag && local.Digest == Pending.Model.Digest;

        async ValueTask<bool> Current(CancellationToken ct) =>
            Active() && !stop.IsCancellationRequested && await _pin.CurrentAsync(_store, ct) &&
            !stop.IsCancellationRequested && Active();

        async ValueTask<SingleRead.Model?> Verify(ModelContext context, CancellationToken ct)
        {
            if (history != null && context.CallNumber == 1)
                await history.Publish(context.Run.ThreadId, Pending.Binding, CancellationToken.None);
            return await Current(ct) && await Installed(ct) ? Pending.Model : null;
        }
    }

    internal static string Receipt(string text, string digest) =>
        System.Text.Json.JsonSerializer.Serialize(new AgentFletch.Tools.FileSystem.Page(null, [new AgentFletch.Tools.FileSystem.Line(1, text[..^1])], 1, 1,
            System.Text.Encoding.UTF8.GetByteCount(text), digest), System.Text.Json.JsonSerializerOptions.Web);

    public void Dispose() => _pin.Dispose();
}
