using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

// One local owner and one writer process. Bindings are dispatcher projections of the
// canonical revisions. Admission and model middleware still consult the store.
internal sealed class OwnerDefinitions(SqliteAgentStore store, Models models, Owner owner, string directory)
{
    private const string Profile = "outline-v1";
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly bool enabled = Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_AGENTS") switch
    {
        null or "outline-v1" => true,
        "off" => false,
        _ => throw new InvalidOperationException("Unknown local agent policy.")
    };

    private readonly OwnerExport? export = OwnerExport.Load(directory);
    // Single-use owner review. Do not cache the draft or ticket in the host.
    private sealed record Review(string Digest, CancellationToken Session, long Started);
    private Review? pending;

    private static string Display(AgentRevision row) => $"Custom · {row.Name} · r{row.Revision} · {row.Id.ToString("N")[..8]}";

    public async Task IncludeHistory(string binding)
    {
        if (!models.Bindings.ContainsKey(binding) && await store.ReadAgentAsync(binding, CancellationToken.None) is { ProfileId: Profile } old)
            models.Bindings.Add(binding, new(binding, binding, null, null, DefinitionId: old.Id, Display: Display(old), Scope: old.ReadScope));
    }

    private async Task Register(AgentRevision row, CancellationToken session = default)
    {
        if (!enabled || row.Archived || row.ProfileId != Profile) return;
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
        var active = models.Bindings.TryGetValue(row.Binding, out var entry) && entry.Available;
        return new
        {
            row.Id,
            row.Name,
            row.Revision,
            row.Binding,
            row.ProfileId,
            row.Archived,
            retired = row.ReadScope != null && !active,
            alias = active ? row.ReadScope?.Alias : null,
            skill = active ? row.ReadScope?.Skills.SingleOrDefault() : null
        };
    }

    public async Task Map(WebApplication app)
    {
        foreach (var row in await store.ActiveAgentsAsync(CancellationToken.None))
            await Register(row);

        var routes = app.MapGroup("/api/definitions");
        routes.MapGet("", async (CancellationToken token) => Results.Ok(new
        {
            profiles = enabled ? new[] { Profile } : [],
            menu = enabled && export != null ? new { export.Alias, export.Skills, export.Generation } : null,
            agents = (await store.ActiveAgentsAsync(token)).Where(r => r.ProfileId == Profile).Select(Summary)
        }));
        routes.MapGet("/{id:guid}", async (Guid id, CancellationToken token) =>
            await store.CurrentAgentAsync(id, token) is { ProfileId: Profile } row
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
            var scoped = !archive && body.TryGetProperty("generation", out _);
            if (review && !scoped || body.EnumerateObject().Count() !=
                (archive ? 1 : id.HasValue ? 4 : 3) + (scoped ? review ? 3 : 4 : 0))
                return Results.BadRequest();
            var expected = id.HasValue ? Field("expectedBinding") : "";
            var name = archive ? "" : Field("name");
            var instructions = archive ? "" : Field("instructions");
            if (!archive && Field("profileId") != Profile) return Results.BadRequest();
            if (!archive && !enabled) return Results.Conflict(new { code = "profile_unavailable" });

            await writes.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                AgentRevision? current = null;
                if (id is Guid key)
                {
                    current = await store.CurrentAgentAsync(key, token);
                    if (current is not { ProfileId: Profile }) return Results.NotFound();
                    if (current.Archived || current.Binding != expected) return Conflict();
                }
                AgentReadScope? scope = null;
                if (scoped)
                {
                    var menu = Field("generation");
                    if (export == null || export.Generation.ToString() != menu) return Results.Conflict();
                    var alias = Field("alias");
                    var skill = Field("skill");
                    scope = export.Select(alias, skill);
                    var ticket = review ? RandomNumberGenerator.GetHexString(64) : Field("ticket");
                    var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                        new { id, expected, name, instructions, alias, skill, menu, ticket })));
                    if (review)
                    {
                        pending = new(digest, expiry, Environment.TickCount64);
                        return Results.Ok(new { ticket, alias, skill });
                    }
                    if (pending is not { } prior || prior.Session != expiry || prior.Digest != digest ||
                        Environment.TickCount64 - prior.Started > 120000)
                        return Results.Conflict(new { code = "review_expired" });
                    pending = null;
                }
                AgentRevision next;
                if (current != null)
                {
                    next = archive ? await store.ArchiveAgentAsync(current.Id, expected, token)
                        : await store.ReviseAccessAsync(current.Id, expected, name, instructions, scope, token);
                    if (models.Bindings.TryGetValue(expected, out var old))
                    {
                        models.Bindings[expected] = old with { Dispatcher = null, Lifetime = null };
                        if (old.Lifetime != null) await old.Lifetime.CancelAsync();
                    }
                }
                else next = await store.CreateAgentAsync(name, instructions, Profile, scope, token);

                // Finish projecting a committed write even if the browser disconnects.
                await Register(next, expiry);
                return Results.Ok(Summary(next));
            }
            finally { writes.Release(); }
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    }
}
