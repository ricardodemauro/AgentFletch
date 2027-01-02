using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

// Only this test executable installs the routes, after acquiring the fake daemon port.
internal sealed class ReadBrowser(string home, string scenario)
{
    private const string Api = "/api/read-sample";
    private readonly object _gate = new();
    private sealed class Slot(ReadTicket ticket, CancellationTokenSource stop) : IDisposable
    {
        internal ReadTicket Ticket => ticket;
        internal CancellationTokenSource Stop => stop;
        internal bool Running;
        public void Dispose() { ticket.Dispose(); stop.Dispose(); }
    }
    private sealed record Offer(Guid Nonce, long Revision, string Workspace, string File, DateTimeOffset ExpiresUtc);
    private sealed record Access(Offer Offer, Guid Generation, CancellationToken Session, CancellationToken Lease)
    {
        internal bool Active => !Session.IsCancellationRequested && !Lease.IsCancellationRequested &&
            Offer.ExpiresUtc > DateTimeOffset.UtcNow;
    }
    private Access? _access;
    private Slot? _slot;
    private WebApplication _receiver = null!;
    private int _calls;
    private int _checks;

    internal static async Task Run(string home, string port, string scenario)
    {
        if (scenario is not ("success" or "lost" or "hold" or "blocked" or "expire" or "wrong-model") ||
            !Path.IsPathFullyQualified(home) || Path.GetFileName(home) != "synthetic-read" ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_AGENTS") != null ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_EXPORT") != null ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_LINK") != null)
            throw new InvalidOperationException();
        Linux.PrivateRoot(home);
        var browser = new ReadBrowser(home, scenario);
        await using var receiver = await SingleReadCheck.Listen(browser.Receive);
        browser._receiver = receiver;
        await WebEntry.Run(["--loopback", home, port], () => throw new InvalidOperationException(),
            readSample: browser.Map);
    }

    private async Task Receive(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.Host.Value != "127.0.0.1:11434" || req.QueryString.HasValue ||
            req.Headers.Keys.Any(k => k is not ("Host" or "Content-Type" or "Content-Length")))
        {
            Console.WriteLine("refused headers");
            ctx.Response.StatusCode = 403;
            return;
        }
        if (req is { Method: "GET", Path.Value: "/api/tags" })
        {
            if (scenario == "blocked" && Interlocked.Increment(ref _checks) == 4)
                await Hold(ctx);
            const string tag = LoopbackOllama.Model;
            await ctx.Response.WriteAsJsonAsync(new
            {
                models = new[] { new { name = tag, model = tag,
                size = 100, digest = new string('a', 64), details = new { format = "gguf", family = "llama" } } }
            });
            return;
        }
        if (req is { Method: "POST", Path.Value: "/v1/chat/completions" })
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var json = doc.RootElement;
            if (json.GetProperty("stream").ValueKind == JsonValueKind.False &&
                json.GetProperty("model").ValueEquals(LoopbackOllama.Model) &&
                json.TryGetProperty("tools", out var tools) && tools.GetArrayLength() == 1 &&
                tools[0].GetProperty("function").GetProperty("name").ValueEquals("read_file"))
            {
                var turn = Interlocked.Increment(ref _calls);
                Console.WriteLine("sample request");
                if (turn == 2 && scenario == "hold") await Hold(ctx);
                if (turn == 2 && scenario == "lost") { ctx.Abort(); return; }
                if (turn <= 2) { await SingleReadCheck.Respond(ctx, scenario, turn); return; }
            }
        }
        ctx.Response.StatusCode = 403;
    }

    private static async Task Hold(HttpContext ctx)
    {
        Console.WriteLine("sample waiting");
        await Task.Delay(TimeSpan.FromSeconds(15), ctx.RequestAborted);
        ctx.Abort();
    }

    private async Task Map(WebApplication app, Owner owner, SessionProvider settings, SqliteAgentStore store,
        Models models, Conversations history)
    {
        _receiver.Lifetime.ApplicationStopping.Register(app.Lifetime.StopApplication);
        var stopping = app.Lifetime.ApplicationStopping;
        var row = (await store.ActiveAgentsAsync(stopping)).SingleOrDefault() ??
            await store.CreateAgentAsync("Verifier", ReadTicket.Instructions, SingleRead.Profile,
                new("manual", ["read_file"], []), stopping);
        if (row.ProfileId != SingleRead.Profile || row.ReadScope is not { Alias: "manual", Readers: ["read_file"], Skills: [] })
            throw new InvalidOperationException();
        models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, null,
            DefinitionId: row.Id, Display: $"Synthetic Verifier · r{row.Revision}", Scope: row.ReadScope, ReadSample: true));

        app.MapPost(Api + "/access", (Selection input, HttpContext ctx) =>
        {
            lock (_gate)
            {
                if (_slot != null || _access is { Active: true } || !owner.Authorized(ctx, out var session) ||
                    settings.LocalSelection(input.Generation, session) is not { Model: LoopbackOllama.Model } ||
                    stopping.IsCancellationRequested) return Results.Conflict();
                var offer = new Offer(Guid.NewGuid(), row.Revision, "manual", "README.md",
                    DateTimeOffset.UtcNow.AddSeconds(scenario == "expire" ? 2 : 120));
                _access = new(offer, input.Generation, session, settings.Grant(input.Generation, session));
                return Results.Ok(offer);
            }
        });
        app.MapPost(Api + "/review", async (HttpContext ctx) =>
        {
            if (!ctx.Request.HasJsonContentType()) return Results.BadRequest();
            JsonDocument body;
            try
            {
                body = await JsonDocument.ParseAsync(ctx.Request.Body, new() { AllowDuplicateProperties = false, MaxDepth = 2 }, ctx.RequestAborted);
            }
            catch (JsonException) { return Results.BadRequest(); }
            using var decision = body;
            var current = await store.CurrentAgentAsync(row.Id, ctx.RequestAborted);
            lock (_gate)
            {
                if (_slot != null || _access is not { Active: true } access ||
                    current?.Binding != row.Binding || !owner.Authorized(ctx, out var session) ||
                    session != access.Session || !settings.CanBind(access.Generation, session) ||
                    stopping.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested ||
                    !JsonElement.DeepEquals(body.RootElement, JsonSerializer.SerializeToElement(
                        new { nonce = access.Offer.Nonce, allowRead = true }))) return Results.Conflict();
                _access = null;
                try
                {
                    var ticket = new ReadTicket(owner, ctx, settings, store, row, Path.Join(home, "manual"),
                        TimeProvider.System, access.Offer.ExpiresUtc);
                    if (!access.Active || ticket.Pending.Model.Generation != access.Generation || ticket.Lease.IsCancellationRequested ||
                        ctx.RequestAborted.IsCancellationRequested || !settings.CanBind(access.Generation, session))
                    {
                        ticket.Dispose();
                        return Results.Conflict();
                    }
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(session, ticket.Lease, stopping);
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
        app.MapPost(Api + "/cancel", (Cancel input, HttpContext ctx) =>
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
        app.MapPost(Api + "/approve", (Delegate)Approve).WithMetadata(new ReviewBody());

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
                            new { consent = true, review = pending.Ticket.Pending }, JsonSerializerOptions.Web)))
                        return Results.Conflict();
                    slot = pending;
                    slot.Running = true;
                    Interlocked.Exchange(ref _calls, 0);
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
    private sealed record Selection(Guid Generation);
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
