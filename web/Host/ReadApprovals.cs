using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

// One pending decision per paired host. The file is opened only after
// explicit local permission. Approval never accepts a user-supplied path.
internal sealed class ReadApprovals(string? root, Guid? workspace, ReviewedExport? registry = null)
{
    private readonly object _gate = new();
    private sealed class Slot(ReadTicket ticket, CancellationTokenSource stop) : IDisposable
    {
        internal ReadTicket Ticket => ticket;
        internal CancellationTokenSource Stop => stop;
        internal bool Running;
        public void Dispose() { ticket.Dispose(); stop.Dispose(); }
    }
    private sealed record Offer(Guid Nonce, long Revision, string Workspace, string File, DateTimeOffset ExpiresUtc);
    private sealed record Access(Offer Offer, Guid Generation, CancellationToken Session, CancellationToken Lease,
        AgentRevision Row, CancellationToken Assignment, string Question, string? Adapter)
    {
        internal bool Active => !Assignment.IsCancellationRequested && !Session.IsCancellationRequested && !Lease.IsCancellationRequested &&
            Offer.ExpiresUtc > DateTimeOffset.UtcNow;
    }
    private Access? _access;
    private Slot? _slot;
    internal void Map(WebApplication app, Owner owner, SessionProvider settings, SqliteAgentStore store,
        Models models, Conversations history, AgentRevision? sample = null, string? question = null,
        string? expectedText = null, bool shortExpiry = false, Action? onStart = null)
    {
        var stopping = app.Lifetime.ApplicationStopping;
        if ((workspace == null) != (sample != null && expectedText != null)) throw new InvalidOperationException();
        var api = workspace == null ? "/api/read-sample" : "/api/read-once";
        app.MapPost(api + "/access", async (Selection input, HttpContext ctx) =>
        {
            var row = sample ?? (input.Id is Guid id ? await store.CurrentAgentAsync(id, ctx.RequestAborted) : null);
            if (row == null || row.Archived || input.Workspace != workspace ||
                !models.Bindings.TryGetValue(row.Binding, out var binding) || !binding.ReadSample ||
                workspace != null && (input.Binding != row.Binding || row.ProfileId != SingleRead.OwnerProfile ||
                    binding.Lifetime is not { IsCancellationRequested: false } ||
                    string.IsNullOrWhiteSpace(input.Question) || input.Question.Length > 512 ||
                    input.Question.Any(char.IsControl))) return Results.Conflict();
            lock (_gate)
            {
                if (_slot != null || _access is { Active: true } || !owner.Authorized(ctx, out var session) ||
                    settings.Eligible(session, out var route) != input.Generation ||
                    input.Adapter != null && (input.Adapter != ReviewedReader.CloudAdapter ||
                        route != SessionProvider.Route || registry == null || !settings.Unified) ||
                    !ReviewedReader.Destination.For(input.Adapter ?? route).Functions ||
                    stopping.IsCancellationRequested) return Results.Conflict();
                var alias = row.ReadScope?.Alias;
                if (alias == null || workspace != null && (registry?.Resolve(alias) == null ||
                    registry.Aliases.Length > 1 && input.Alias != alias || input.Alias != null && input.Alias != alias))
                    return Results.Conflict();
                var offer = new Offer(Guid.NewGuid(), row.Revision, alias, "README.md",
                    DateTimeOffset.UtcNow.AddSeconds(shortExpiry ? 2 : 120));
                _access = new(offer, input.Generation, session, settings.Grant(input.Generation, session),
                    row, binding.Lifetime?.Token ?? session, question ?? input.Question!, input.Adapter);
                return Results.Ok(offer);
            }
        }).WithMetadata(new ReviewBody());
        app.MapPost(api + "/review", async (HttpContext ctx) =>
        {
            if (!ctx.Request.HasJsonContentType()) return Results.BadRequest();
            JsonDocument body;
            try
            {
                body = await JsonDocument.ParseAsync(ctx.Request.Body, new() { AllowDuplicateProperties = false, MaxDepth = 2 }, ctx.RequestAborted);
            }
            catch (JsonException) { return Results.BadRequest(); }
            using var decision = body;
            Access access;
            lock (_gate)
            {
                if (_access is not { Active: true } candidate) return Results.Conflict();
                access = candidate;
            }
            var row = access.Row;
            var current = await store.CurrentAgentAsync(row.Id, ctx.RequestAborted);
            lock (_gate)
            {
                if (_slot != null || !ReferenceEquals(_access, access) || !access.Active ||
                    current?.Binding != row.Binding || !owner.Authorized(ctx, out var session) ||
                    session != access.Session || !settings.CanBind(access.Generation, session) ||
                    stopping.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested ||
                    !JsonElement.DeepEquals(body.RootElement, JsonSerializer.SerializeToElement(
                        new { nonce = access.Offer.Nonce, allowRead = true }))) return Results.Conflict();
                _access = null;
                try
                {
                    var entry = registry?.Resolve(access.Offer.Workspace);
                    if (workspace != null && entry == null) return Results.Conflict();
                    var ticket = new ReadTicket(owner, ctx, settings, store, row, entry?.Root ?? root!, TimeProvider.System,
                        access.Question, expectedText, access.Offer.ExpiresUtc, models, workspace, access.Assignment, registry, access.Adapter);
                    if (entry?.Digest != null && ticket.Pending.Digest != entry.Digest || registry?.Current() == false ||
                        !access.Active || ticket.Pending.Model.Generation != access.Generation || ticket.Lease.IsCancellationRequested ||
                        ctx.RequestAborted.IsCancellationRequested || !settings.CanBind(access.Generation, session))
                    {
                        ticket.Dispose();
                        return Results.Conflict();
                    }
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(session, ticket.Lease, stopping, access.Assignment);
                    var slot = _slot = new Slot(ticket, stop);
                    var remaining = ticket.Pending.ExpiresUtc - DateTimeOffset.UtcNow;
                    stop.CancelAfter(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining);
                    _ = Retire(slot, stop.Token);
                    return Results.Ok(ticket.Pending);
                }
                catch (Exception ex) when (ex is Rejected or UnauthorizedAccessException or InvalidOperationException or IOException)
                { return Results.Conflict(); }
            }
        });
        app.MapPost(api + "/cancel", (Cancel input, HttpContext ctx) =>
        {
            lock (_gate)
            {
                if (!owner.Authorized(ctx, out var session)) return Results.Conflict();
                if (_access is { } offer && offer.Session == session && offer.Offer.Nonce == input.Nonce)
                {
                    _access = null;
                    return Results.NoContent();
                }
                if (_slot is not { } slot ||
                    !settings.CanBind(slot.Ticket.Pending.Model.Generation, session) ||
                    slot.Ticket.Pending.Nonce != input.Nonce) return Results.Conflict();
                slot.Stop.Cancel();
                if (!slot.Running) Clear(slot);
                return Results.NoContent();
            }
        });
        app.MapPost(api + "/approve", (Delegate)Approve).WithMetadata(new ReviewBody());

        async Task<IResult> Approve(HttpContext ctx)
        {
            if (!ctx.Request.HasJsonContentType()) return Results.BadRequest();
            JsonDocument body;
            try
            {
                body = await JsonDocument.ParseAsync(ctx.Request.Body, new() { AllowDuplicateProperties = false, MaxDepth = 5 }, ctx.RequestAborted);
            }
            catch (JsonException) { return Results.BadRequest(); }
            Slot slot;
            using (body)
                lock (_gate)
                {
                    if (_slot is not { Running: false } pending || pending.Stop.IsCancellationRequested ||
                        pending.Ticket.Pending.ExpiresUtc <= DateTimeOffset.UtcNow ||
                        !owner.Authorized(ctx, out var session) || !settings.CanBind(pending.Ticket.Pending.Model.Generation, session) ||
                        !JsonElement.DeepEquals(body.RootElement, JsonSerializer.SerializeToElement(
                            new { consent = true, nonce = pending.Ticket.Pending.Nonce }, JsonSerializerOptions.Web)))
                        return Results.Conflict();
                    slot = pending;
                    slot.Running = true;
                    onStart?.Invoke();
                }
            try
            {
                var result = await slot.Ticket.Approve(ctx, slot.Ticket.Pending, true, history, slot.Stop.Token);
                if (result.Run.Status != RunStatus.Completed || slot.Stop.IsCancellationRequested ||
                    !owner.Authorized(ctx, out var session) || !settings.CanBind(slot.Ticket.Pending.Model.Generation, session)) return Results.Conflict();
                return Results.Ok(new { id = result.Run.ThreadId });
            }
            catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException or InvalidOperationException or IOException)
            { return Results.Conflict(); }
            finally { lock (_gate) Clear(slot); }
        }
    }

    private async Task Retire(Slot slot, CancellationToken token)
    {
        try { await Task.Delay(Timeout.Infinite, token); }
        catch (OperationCanceledException) { lock (_gate) if (!slot.Running) Clear(slot); }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Selection(Guid Generation, Guid? Id = null, string? Binding = null,
        Guid? Workspace = null, string? Question = null, string? Alias = null, string? Adapter = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Cancel(Guid Nonce);
    private void Clear(Slot slot)
    {
        if (_slot != slot) return;
        _slot = null;
        if (!slot.Stop.IsCancellationRequested) slot.Stop.Cancel();
        slot.Dispose();
    }
}
