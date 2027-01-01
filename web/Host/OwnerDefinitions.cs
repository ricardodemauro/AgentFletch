using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

// One local owner and one writer process. Bindings are dispatcher projections of the
// canonical revisions. Admission and model middleware still consult the store.
internal sealed class OwnerDefinitions(SqliteAgentStore store, Models models, Owner owner)
{
    private const string Profile = "outline-v1";
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly bool enabled = Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_AGENTS") switch
    {
        null or "outline-v1" => true,
        "off" => false,
        _ => throw new InvalidOperationException("Unknown local agent policy.")
    };

    private static string Display(AgentRevision row) => $"Custom · {row.Name} · r{row.Revision} · {row.Id.ToString("N")[..8]}";

    public async Task IncludeHistory(string binding)
    {
        if (!models.Bindings.ContainsKey(binding) && await store.ReadAgentAsync(binding, CancellationToken.None) is { ProfileId: Profile } old)
            models.Bindings.Add(binding, new(binding, binding, null, null, DefinitionId: old.Id, Display: Display(old)));
    }

    private async Task Register(AgentRevision row)
    {
        if (!enabled || row.ReadScope != null || row.Archived || row.ProfileId != Profile) return;
        var lifetime = new CancellationTokenSource();
        var agent = await AgentRevision.ResolveAsync(store, row.Binding,
            (id, profile) => id == row.Id && profile == Profile && !lifetime.IsCancellationRequested
                ? models.DraftAgents["Outline"].Model : null, CancellationToken.None);
        var registered = new AgentRegistry([agent]).Get(row.Binding);
        var dispatcher = new PiDispatcher(store, registered.Definition, new PiModel("local", "mock", "Outline"));
        models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, dispatcher, DefinitionId: row.Id, Display: Display(row), Lifetime: lifetime));
    }

    private static object Summary(AgentRevision row) =>
        new { row.Id, row.Name, row.Revision, row.Binding, row.ProfileId, row.Archived };

    public async Task Map(WebApplication app)
    {
        foreach (var row in await store.ActiveAgentsAsync(CancellationToken.None))
            await Register(row);

        var routes = app.MapGroup("/api/definitions");
        routes.MapGet("", async (CancellationToken token) => Results.Ok(new
        {
            profiles = enabled ? new[] { Profile } : [],
            agents = (await store.ActiveAgentsAsync(token)).Where(r => r.ProfileId == Profile && r.ReadScope == null).Select(Summary)
        }));
        routes.MapGet("/{id:guid}", async (Guid id, CancellationToken token) =>
            await store.CurrentAgentAsync(id, token) is { ProfileId: Profile, ReadScope: null } row
                ? Results.Ok(new { agent = Summary(row), row.Instructions }) : Results.NotFound());
        routes.MapPost("", (Delegate)((HttpContext context) => Change(context, null, false))).WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}", (Guid id, HttpContext context) => Change(context, id, false)).WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}/archive", (Guid id, HttpContext context) => Change(context, id, true)).WithMetadata(new ReviewBody());
    }

    private static IResult Conflict() => Results.Conflict(new { code = "revision_conflict" });

    private async Task<IResult> Change(HttpContext context, Guid? id, bool archive)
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
            if (body.ValueKind != JsonValueKind.Object ||
                body.EnumerateObject().Count() != (archive ? 1 : id.HasValue ? 4 : 3))
                return Results.BadRequest();
            var expected = id.HasValue ? Field("expectedBinding") : "";
            var name = archive ? "" : Field("name");
            var instructions = archive ? "" : Field("instructions");
            if (!archive && Field("profileId") != Profile) return Results.BadRequest();
            if (!archive && !enabled) return Results.Conflict(new { code = "profile_unavailable" });

            await writes.WaitAsync(token);
            try
            {
                AgentRevision next;
                if (id is Guid key)
                {
                    var current = await store.CurrentAgentAsync(key, token);
                    if (current is not { ProfileId: Profile, ReadScope: null }) return Results.NotFound();
                    if (current.Archived || current.Binding != expected) return Conflict();
                    next = archive ? await store.ArchiveAgentAsync(key, expected, token)
                        : await store.ReviseAgentAsync(key, expected, name, instructions, token);
                    if (models.Bindings.TryGetValue(expected, out var old))
                    {
                        models.Bindings[expected] = old with { Dispatcher = null, Lifetime = null };
                        if (old.Lifetime != null) await old.Lifetime.CancelAsync();
                    }
                }
                else next = await store.CreateAgentAsync(name, instructions, Profile, token);

                // Finish projecting a committed write even if the browser disconnects.
                await Register(next);
                return Results.Ok(Summary(next));
            }
            finally { writes.Release(); }
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    }
}
