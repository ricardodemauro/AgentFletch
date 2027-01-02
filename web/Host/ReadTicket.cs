using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

// The authenticated session and pinned file stay server-side.
// Only a paired, explicitly consenting owner can exchange this exact review.
internal sealed class ReadTicket : IDisposable
{
    private readonly ReviewedExport? _registry;
    private readonly Models? _models;
    private readonly Guid? _workspace;
    private readonly CancellationToken _assignment;
    private readonly ReviewedReader.Destination _target;
    internal sealed record Review(Guid Nonce, string Binding, long Revision, string SystemText, string Prompt,
        SingleRead.Model Model, string File, string Text, string Digest, DateTimeOffset ExpiresUtc,
        string Disclosure, string Endpoint, Guid? Workspace);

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
        AgentRevision row, string root, TimeProvider clock, string question, string? expectedText,
        DateTimeOffset? expiresUtc = null, Models? models = null, Guid? workspace = null, CancellationToken assignment = default, ReviewedExport? registry = null, string? adapter = null)
    {
        if (!owner.MutationAllowed(request.Request) || !owner.Authorized(request, out _session) ||
            settings.Eligible(_session, out var route) is not { } generation ||
            (expectedText == null && (models == null || workspace == null || !assignment.CanBeCanceled || assignment.IsCancellationRequested)))
            throw new UnauthorizedAccessException();
        _owner = owner;
        _settings = settings;
        _store = store;
        _models = models;
        _workspace = workspace;
        _assignment = assignment;
        _registry = registry;
        _lease = settings.Grant(generation, _session);
        _target = ReviewedReader.Destination.For(adapter ?? route);
        if (_target.SessionRoute != route || adapter != null && (registry == null || adapter != ReviewedReader.CloudAdapter))
            throw new UnauthorizedAccessException();
        var local = settings.LocalSelection(generation, _session);
        if (!_target.Functions || (local == null ? !settings.Google && adapter == null : local.Model != _target.Model))
            throw new UnauthorizedAccessException();
        var model = new SingleRead.Model(_target.Model, local?.Digest, generation) { HostedRoute = local == null ? _target.Route : null };
        var system = new AgentIdentity(row.Id.ToString("N"), row.Name).Compose(row.Instructions);
        _pin = expectedText == null ? SingleRead.Preview(root, row, model, question, _session)
            : new(root, new(row, model, question, Document.Hash(System.Text.Encoding.UTF8.GetBytes(expectedText))), _session, clock);
        try
        {
            var text = _pin.PreviewText;
            var digest = _pin.Pending.FileDigest;
            Pending = new(Guid.NewGuid(), row.Binding, row.Revision, system, question, model, "README.md", text, digest,
                expiresUtc ?? clock.GetUtcNow().AddSeconds(120),
                "Fresh thread, 90 seconds maximum. Up to two requests of 16 KiB and 512 output tokens each. " +
                "Send the displayed system text, question, model tag and read_file schema. After one read, send these again with " +
                "the tool call, file line, size, digest and any provider continuation signature. No prior history. Results stay in local history. " +
                "Cancel stops future sends but cannot recall sent data. " +
                (adapter == ReviewedReader.CloudAdapter
                    ? "Ollama Cloud · GPT-OSS 120B · reviewed tool calls. This session’s key authenticates both requests. " +
                      "Ollama describes transient processing without training and collects account and usage metadata. " +
                      "Access and tier unverified. Charges may apply. Do not send sensitive data."
                    : local == null
                    ? "Google Gemini uses this session’s key for authentication. Account and tier unverified. Charges may apply. " +
                      "Unpaid content may be reviewed by people and used to improve products. Google retains prompts, context and outputs " +
                      "for 55 days for abuse monitoring. Other processing may last longer. Do not send sensitive data."
                    : "Check /api/tags before sending. The daemon could forward data. Only approve with cloud disabled and external egress blocked."),
                _target.Endpoint, workspace);
            _review = new(_session, row.Binding, Pending.Nonce, _target, generation, system, question, Receipt(text, digest), workspace);
        }
        catch { _pin.Dispose(); throw; }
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
            _target, Pending.Model.Generation, Pending.SystemText,
            Pending.Prompt, Receipt(Pending.Text, Pending.Digest), _workspace);
        async ValueTask<ReviewedReader.Scope?> Check(CancellationToken ct) => await Current(ct) ? _review : null;
        var approval = new ReviewedReader.Consent(_review);
        using var client = _models != null ? _models.CreateReader(scope, approval, Check, Installed, Pending)
            : new ReviewedReader(scope, approval, Check, Installed, () => ProviderClient.Transport(true),
                transport => new ReadTransport(Pending, transport));
        return await _pin.RunAsync(_store, session, _pin.Pending,
            () => Active() ? (Pending.Model, client) : null, stop.Token, Verify, client.Bind);

        async ValueTask<bool> Installed(CancellationToken ct) =>
            Pending.Model.HostedRoute != null || (await LoopbackOllama.Inventory(ct))?.Contains(
                new(LoopbackOllama.Route, Pending.Model.Tag, Pending.Model.Digest!)) == true;

        bool Active() => _registry?.Current() != false && !_lease.IsCancellationRequested && !_session.IsCancellationRequested &&
            !_assignment.IsCancellationRequested && _settings.CanBind(Pending.Model.Generation, _session, _target.SessionRoute) &&
            (Pending.Model.HostedRoute != null || _settings.LocalSelection(Pending.Model.Generation, _session) is { } local &&
                local.Model == Pending.Model.Tag && local.Digest == Pending.Model.Digest);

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
