using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Tools.FileSystem;
using AgentFletch.Storage.Sqlite;

// One local owner and one writer process. Bindings are dispatcher projections of the
// canonical revisions. Admission and model middleware still consult the store.
internal sealed class OwnerDefinitions(SqliteAgentStore store, Models models, Owner owner, string directory, CancellationToken stopping, ReviewedExport? reviewed)
{
    private const string Profile = "outline-v1", Cloud = "owner-ollama-gpt-oss-120b-v1", Loop = "owner-loopback-llama32-1b-v1";

    private const string Lite = "owner-gemini-31-lite-v1", Fast = "owner-gemini-35-lite-v1";
    private static string? Destination(string profile) => profile switch
    {
        Lite => "Google · " + Gemini.Lite,
        Fast => "Google · " + Gemini.Fast,
        Cloud => "Ollama Cloud · " + SessionProvider.Model,
        Loop => "Ollama loopback · " + LoopbackOllama.Model,
        _ => null
    };

    private static bool Known(AgentRevision row) => row.ProfileId == Profile ||
        row.ProfileId == SingleRead.OwnerProfile && row.ReadScope is { Alias: "manual" or "guide" or "notice", Readers: ["read_file"], Skills: [] } ||
        row.ReadScope == null && (row.ProfileId is Cloud or Loop or Lite or Fast || OwnerLink.Known(row.ProfileId));

    private readonly OwnerLink? link = OwnerLink.Configure();

    private sealed record Choice(string ProfileId, string Destination, Guid Generation, bool Loopback, bool ReviewedRead, string? ReadAdapter);

    private Choice? Eligible(CancellationToken session)
    {
        if (!enabled || models.Session is not { } provider || provider.Eligible(session, out var route) is not Guid revision)
            return null;
        var profile = route switch { Gemini.LiteRoute => Lite, Gemini.FastRoute => Fast, LoopbackOllama.Route => Loop, SessionProvider.Route => Cloud, _ => throw new InvalidOperationException() };
        var adapter = profile == Cloud && reviewed?.Current() == true ? ReviewedReader.CloudAdapter : null;
        return new(profile, Destination(profile)!, revision, profile == Loop, ReviewedReader.Destination.For(adapter ?? route).Functions, adapter);
    }
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly bool enabled = Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_AGENTS") switch
    {
        null or "outline-v1" => true,
        "off" => false,
        _ => throw new InvalidOperationException("Unknown local agent policy.")
    };

    private readonly OwnerExport? export = reviewed == null ? OwnerExport.Load(directory) : null;
    // Single-use owner review. Do not cache the draft or ticket in the host.
    private sealed record Review(string Digest, CancellationToken Session, long Started);
    private Review? pending;

    private static string Display(AgentRevision row) => $"Custom · {row.Name} · r{row.Revision} · {row.Id.ToString("N")[..8]}";

    public async Task IncludeHistory(string binding)
    {
        if (!models.Bindings.ContainsKey(binding) && await store.ReadAgentAsync(binding, CancellationToken.None) is { } old && Known(old))
            models.Bindings.Add(binding, new(binding, binding, null, null, DefinitionId: old.Id, Display: Display(old), Scope: old.ReadScope, ReadSample: old.ProfileId == SingleRead.OwnerProfile, Destination: Destination(old.ProfileId), LocalLink: OwnerLink.Known(old.ProfileId)));
    }

    private async Task Register(AgentRevision row, CancellationToken session = default, Choice? choice = null, bool linked = false)
    {
        if (!enabled || row.Archived || !Known(row)) return;
        if (row.ProfileId == SingleRead.OwnerProfile)
        {
            // A history projection only. No ordinary Pi dispatcher can attach.
            if (reviewed?.Resolve(row.ReadScope?.Alias) == null || !session.CanBeCanceled || session.IsCancellationRequested) return;
            models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, null, DefinitionId: row.Id,
                Display: Display(row), Lifetime: CancellationTokenSource.CreateLinkedTokenSource(session, stopping),
                Scope: row.ReadScope, ReadSample: true));
            return;
        }
        if (OwnerLink.Known(row.ProfileId))
        {
            if (!linked || link?.Route.ProfileId != row.ProfileId || !session.CanBeCanceled || session.IsCancellationRequested)
                return;
            var access = CancellationTokenSource.CreateLinkedTokenSource(session, stopping);
            var panel = await link.Bind(store, row, directory, access.Token, stopping);
            models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, null, DefinitionId: row.Id,
                Display: Display(row), Lifetime: access, LocalLink: true, Panel: panel));
            return;
        }
        if (row.ProfileId != Profile)
        {
            // A persisted profile identifies historical routing only. Never restore a lease.
            if (choice == null || choice.ProfileId != row.ProfileId || Eligible(session) != choice) return;
            var provider = models.Session!;
            var option = models.Options.Single(m => m.Id == provider.SavedRoute);
            var lease = provider.Grant(choice.Generation, session);
            var access = CancellationTokenSource.CreateLinkedTokenSource(session, lease);
            bool Allowed(AgentRevision current) => current.Binding == row.Binding && current.ProfileId == choice.ProfileId &&
                !access.IsCancellationRequested && provider.CanBind(choice.Generation, session);
            var registration = await AgentRevision.ResolveSessionAsync(store, row.Binding,
                models.Placeholder(option), Models.TextLimits(), Allowed, context =>
                    Conversations.CatalogAgent(directory, context.Run.ThreadId) == row.Binding
                        ? models.Acquire(context, option, access.Token) : null, CancellationToken.None, models.SessionTelemetry(option));
            var definition = new AgentRegistry([registration]).Get(row.Binding).Definition;
            var remote = new PiDispatcher(store, definition, new PiModel(option.Provider == "Google" ? "google-generative-ai" : "openai-completions", option.Provider, option.Model));
            models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, remote, DefinitionId: row.Id,
                Display: Display(row), Lifetime: access, ProviderRevision: choice.Generation, Destination: choice.Destination));
            return;
        }
        if (row.ReadScope != null)
        {
            // Reopening a database never grants access, even with the same export.
            if (export == null || !session.CanBeCanceled || session.IsCancellationRequested) return;
            var access = CancellationTokenSource.CreateLinkedTokenSource(session);
            var reader = await export.Bind(store, row, access.Token);
            var resolved = new AgentRegistry([reader]).Get(row.Binding);
            var pi = new PiDispatcher(store, resolved.Definition, new PiModel("local", "mock", "Reader"));
            models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, pi,
                DefinitionId: row.Id, Display: Display(row), Lifetime: access, Scope: row.ReadScope));
            return;
        }
        var lifetime = new CancellationTokenSource();
        var agent = await AgentRevision.ResolveAsync(store, row.Binding,
            (id, profile) => id == row.Id && profile == Profile && !lifetime.IsCancellationRequested
                ? models.DraftAgents["Outline"].Model : null, CancellationToken.None);
        var registered = new AgentRegistry([agent]).Get(row.Binding);
        var dispatcher = new PiDispatcher(store, registered.Definition, new PiModel("local", "mock", "Outline"));
        models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, dispatcher, DefinitionId: row.Id, Display: Display(row), Lifetime: lifetime));
    }

    private object Summary(AgentRevision row)
    {
        var active = models.Bindings.TryGetValue(row.Binding, out var entry) && (entry.Available || entry.ReadSample && reviewed?.Current() == true && entry.Lifetime is { IsCancellationRequested: false });
        return new
        {
            row.Id,
            row.Name,
            row.Revision,
            row.Binding,
            row.ProfileId,
            row.Archived,
            retired = (row.ReadScope != null || row.ProfileId != Profile) && !active,
            linked = OwnerLink.Known(row.ProfileId),
            destination = Destination(row.ProfileId),
            alias = active ? row.ReadScope?.Alias : null,
            skill = active ? row.ReadScope?.Skills.SingleOrDefault() : null
        };
    }

    public async Task Map(WebApplication app, Conversations history)
    {
        if (enabled && reviewed != null)
            new ReadApprovals(null, reviewed.Generation, reviewed).Map(app, owner, models.Session!, store, models, history);
        foreach (var row in await store.ActiveAgentsAsync(CancellationToken.None))
            await Register(row);

        var routes = app.MapGroup("/api/definitions");
        routes.MapGet("", async (HttpContext http, CancellationToken token) => Results.Ok(new
        {
            provider = owner.Authorized(http, out var currentSession) ? Eligible(currentSession) : null,
            link = enabled ? link?.Menu : null,
            profiles = enabled ? new[] { Profile } : [],
            menu = enabled && reviewed?.Current() == true
                ? (object)new { alias = reviewed.Aliases[0], aliases = reviewed.Aliases, skills = Array.Empty<string>(), reviewed.Generation, oneFile = true, exportId = reviewed.Id }
                : enabled && export != null ? new { export.Alias, export.Skills, export.Generation, oneFile = false } : null,
            agents = (await store.ActiveAgentsAsync(token)).Where(Known).Select(Summary)
        }));
        routes.MapGet("/{id:guid}", async (Guid id, CancellationToken token) =>
            await store.CurrentAgentAsync(id, token) is { } row && Known(row)
                ? Results.Ok(new { agent = Summary(row), row.Instructions }) : Results.NotFound());
        routes.MapPost("/review", (Delegate)((HttpContext context) => Change(context, null, false, true))).WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}/review", (Guid id, HttpContext context) => Change(context, id, false, true)).WithMetadata(new ReviewBody());
        routes.MapPost("", (Delegate)((HttpContext context) => Change(context, null, false))).WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}", (Guid id, HttpContext context) => Change(context, id, false)).WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}/archive", (Guid id, HttpContext context) => Change(context, id, true)).WithMetadata(new ReviewBody());
    }

    private static IResult Conflict() => Results.Conflict(new { code = "revision_conflict" });

    private async Task<IResult> Change(HttpContext context, Guid? id, bool archive, bool review = false)
    {
        if (!context.Request.HasJsonContentType()) return Results.BadRequest();
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body,
                new() { AllowDuplicateProperties = false, MaxDepth = 1 }, context.RequestAborted);
            if (!owner.Authorized(context, out var expiry)) return Results.Unauthorized();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(expiry, context.RequestAborted);
            var token = cancellation.Token;
            var body = document.RootElement;
            string Field(string key)
            {
                if (!body.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
                    throw new ArgumentException();
                try { return value.GetString()!; }
                catch (InvalidOperationException) { throw new JsonException(); }
            }
            if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest();
            var profile = archive ? Profile : Field("profileId");
            var remote = profile is Cloud or Loop or Lite or Fast;
            var linked = OwnerLink.Known(profile);
            var once = profile == SingleRead.OwnerProfile;
            if (!once && !linked && !remote && profile != Profile) return Results.BadRequest();
            var scoped = !archive && body.TryGetProperty("generation", out _);
            if (review && !scoped || body.EnumerateObject().Count() !=
                (archive ? 1 : id.HasValue ? 4 : 3) + (scoped ? (linked ? 2 : remote ? 1 : 3) + (review ? 0 : 1) : 0))
                return Results.BadRequest();
            var expected = id.HasValue ? Field("expectedBinding") : "";
            var name = archive ? "" : Field("name");
            var instructions = archive ? "" : Field("instructions");
            if ((remote || linked || once) && !scoped) return Results.BadRequest();
            if (!archive && !enabled) return Results.Conflict(new { code = "profile_unavailable" });

            await writes.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                AgentRevision? current = null;
                if (id is Guid key)
                {
                    current = await store.CurrentAgentAsync(key, token);
                    if (current == null || !Known(current)) return Results.NotFound();
                    if (!archive && (current.ProfileId == SingleRead.OwnerProfile) != once) return Results.BadRequest();
                    if (current.Archived || current.Binding != expected) return Conflict();
                }
                AgentReadScope? scope = null;
                Choice? choice = null;
                if (scoped)
                {
                    var menu = Field("generation");
                    var alias = "";
                    var skill = "";
                    var target = linked ? Field("target") : null;
                    if (linked)
                    {
                        if (current?.ReadScope != null || current?.ProfileId is Cloud or Loop or Lite or Fast) return Results.BadRequest();
                        if (link?.Matches(profile, menu, target!) != true) return Results.Conflict();
                    }
                    else if (remote)
                    {
                        if (current?.ReadScope != null || current != null && OwnerLink.Known(current.ProfileId)) return Results.BadRequest();
                        choice = Eligible(expiry);
                        if (choice == null || choice.ProfileId != profile || choice.Generation.ToString() != menu)
                            return Results.Conflict();
                    }
                    else
                    {
                        if (current != null && current.ProfileId != profile) return Results.BadRequest();
                        if ((reviewed?.Generation ?? export?.Generation)?.ToString() != menu || reviewed?.Current() == false) return Results.Conflict();
                        alias = Field("alias");
                        skill = Field("skill");
                        if (once != (reviewed != null) || once && (reviewed!.Resolve(alias) == null || skill != "" ||
                            System.Text.Encoding.UTF8.GetByteCount(instructions) > 2048)) return Results.BadRequest();
                        scope = once ? new(alias, ["read_file"], []) : export!.Select(alias, skill);
                    }
                    var ticket = review ? RandomNumberGenerator.GetHexString(64) : Field("ticket");
                    var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                        new { id, expected, name, instructions, profile, target, alias, skill, menu, ticket })));
                    if (review)
                    {
                        pending = new(digest, expiry, Environment.TickCount64);
                        return Results.Ok(new { ticket, alias, skill, provider = choice, link = linked ? link!.Menu : null });
                    }
                    if (pending is not { } prior || prior.Session != expiry || prior.Digest != digest ||
                        Environment.TickCount64 - prior.Started > 120000)
                        return Results.Conflict(new { code = "review_expired" });
                    pending = null;
                }
                // A replacement during save may leave only an inert revision, never a new grant.
                using var saving = choice == null ? null : CancellationTokenSource.CreateLinkedTokenSource(token,
                    models.Session!.Grant(choice.Generation, expiry));
                var commit = saving?.Token ?? token;
                commit.ThrowIfCancellationRequested();
                AgentRevision next;
                if (current != null)
                {
                    next = archive ? await store.ArchiveAgentAsync(current.Id, expected, token)
                        : linked || remote || !once && current.ProfileId != Profile
                        ? await store.ReviseModelAsync(current.Id, expected, name, instructions, profile, commit)
                        : await store.ReviseAccessAsync(current.Id, expected, name, instructions, scope, token);
                    if (models.Bindings.TryGetValue(expected, out var old))
                    {
                        models.Bindings[expected] = old with { Dispatcher = null, Lifetime = null };
                        if (old.Lifetime != null) await old.Lifetime.CancelAsync();
                    }
                }
                else next = await store.CreateAgentAsync(name, instructions, profile, scope, commit);

                // Finish projecting a committed write even if the browser disconnects.
                await Register(next, expiry, choice, linked);
                return Results.Ok(Summary(next));
            }
            finally { writes.Release(); }
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    }
}
