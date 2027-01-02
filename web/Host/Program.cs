using System.Net;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ProviderFixture")]

#if LOCAL_CONTAINER
return await LocalContainer.Run(args);
#else
await WebEntry.Run(args, ProviderClient.Transport);
#endif

internal static class WebEntry
{
    internal static async Task Run(string[] args, Func<HttpMessageHandler> transport, TimeSpan? workspaceFixtureTimeout = null, ResearchSample? research = null, IScheduleSample? sample = null, TimeProvider? scheduleClock = null,
        Func<WebApplication, Owner, SessionProvider, SqliteAgentStore, Models, Conversations, Task>? readSample = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? containerCertificate = null)
    {
        SessionProvider? sessionProvider = null;
        string? manual = null;
        if (args is ["--review-reader", var revision, _, ..])
        {
            if (containerCertificate != null || readSample != null || !Guid.TryParseExact(revision, "N", out _))
                throw new InvalidOperationException("Use a prepared private export.");
            manual = revision;
            args = ["--workspace", .. args[2..]];
        }
        var unified = args is ["--workspace", _, ..];
        if (args is ["--workspace" or "--ollama" or "--loopback" or "--gemini", _, ..])
        {
            if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(args[1]) ||
                new[] { "OLLAMA_API_KEY", "OPENROUTER_API_KEY", "AGENTFLETCH_PERSONAL", "AGENTFLETCH_WORKSPACE",
                    "AGENTFLETCH_LOCAL_SCHEDULES", "AGENTFLETCH_PLANNER", "AGENTFLETCH_EDITOR", "AGENTFLETCH_DIRECTORY",
                    "AGENTFLETCH_CHECKLIST", "AGENTFLETCH_SKILL_AUTHOR", "AGENTFLETCH_RESEARCH" }
                .Any(name => Environment.GetEnvironmentVariable(name) != null))
                throw new InvalidOperationException("Use a clean local provider session.");
            if (unified && (Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_EXPORT") != null ||
                Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_LINK") != null))
                throw new InvalidOperationException("Use a clean local provider session.");
            if (!unified) sessionProvider = new(args[0] == "--loopback", args[0] == "--gemini");
            args = args[1..];
        }
        var initialize = args is ["--init-host", _];
        var hosted = initialize || args is ["--hosted", _, _];
        if (hosted && Environment.GetEnvironmentVariable("AGENTFLETCH_SKILL_AUTHOR") == SkillProposal.Mode)
            throw new InvalidOperationException("Skill proposals require local mode.");
        if (hosted && Environment.GetEnvironmentVariable("AGENTFLETCH_EDITOR") != null)
            throw new InvalidOperationException("Workspace editing requires local mode.");
        var gateway = OwnerGateway.Configure(hosted);
        if (hosted) args = args[1..];
        if (args.Length is < 1 or > 2 || !Path.IsPathFullyQualified(args[0]))
            throw new ArgumentException("Supply an absolute private data directory and optional port.");
        var directory = Path.GetFullPath(args[0]);
        var port = args.Length == 2 ? int.Parse(args[1]) : 7246;
        if (port is < 1024 or > 65535 || directory.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a dedicated directory outside the application and a port above 1023.");
        var host = gateway?.Host ?? $"localhost:{port}";
        var origin = $"https://{host}";
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (hosted && !Directory.Exists(directory))
            throw new InvalidDataException("Missing owner directory.");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(directory).LinkTarget != null)
            throw new ArgumentException("Use a private directory without links.");
        OwnerGateway.CheckDirectory(directory, hosted, initialize);
        var mode = initialize ? FileMode.CreateNew : hosted ? FileMode.Open : FileMode.OpenOrCreate;
        using var exclusive = new FileStream(Path.Combine(directory, "owner.lock"), mode,
            FileAccess.ReadWrite, FileShare.None);
        if (!hosted && exclusive.Length != 0)
            throw new InvalidDataException("Reserved owner storage.");
        gateway?.Bind(directory, exclusive, initialize);
        var store = hosted && !initialize
            ? await SqliteAgentStore.OpenExistingAsync(directory)
            : await SqliteAgentStore.OpenAsync(directory);
        if (initialize) return;
        if (unified) sessionProvider = new(false, preference: Path.Join(directory, "preferred-model"), container: containerCertificate != null);
        var owner = new Owner(directory, !hosted, sessionProvider);
        owner.Reset();


        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 1024;
            if (containerCertificate == null)
                options.Listen(IPAddress.Loopback, port, listener => listener.UseHttps());
            else
                options.Listen(File.Exists("/.dockerenv") ? IPAddress.Any : IPAddress.Loopback, port,
                    listener => listener.UseHttps(containerCertificate));
        });
        var app = builder.Build();
        var stopping = app.Lifetime.ApplicationStopping;
        using var telemetry = new LocalTelemetry();
        using var operations = new OperationalLog(telemetry.Enabled);
        var schedules = ScriptSession.Configure(directory, hosted, stopping, operations, scheduleClock);
        if (sample != null && schedules != null) throw new InvalidOperationException("Conflicting schedule modes.");
        await using var session = sample ?? schedules;
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_PLANNER") is string planner &&
            (planner is not ("weekly-v1" or "weekly-ollama-v1") || hosted || session != null))
            throw new InvalidOperationException("The weekly planner requires local planning-only mode.");
        var models = new Models(store, directory, transport, workspaceFixtureTimeout, research, operations, sessionProvider);
        var threads = new Conversations(store, models, directory, stopping);
        var reviewed = manual != null ? ReviewedExport.Legacy(directory, manual)
            : unified && containerCertificate == null ? ReviewedExport.Discover(directory) : null;
        var definitions = hosted ? null : new OwnerDefinitions(store, models, owner, directory, stopping, reviewed);
        if (definitions != null) await definitions.Map(app, threads);
        if (readSample != null)
        {
            if (hosted || sessionProvider is not { Loopback: true }) throw new InvalidOperationException();
            await readSample(app, owner, sessionProvider, store, models, threads);
        }
        await threads.InspectStartupAsync(definitions);
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.ContentSecurityPolicy = $"default-src 'self'; connect-src 'self' wss://{host}; frame-ancestors 'none'; base-uri 'self'; object-src 'none'; form-action 'none'";
            response.Headers["Referrer-Policy"] = "no-referrer";
            var socket = context.WebSockets.IsWebSocketRequest;
            var mutation = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsConnect(request.Method);
            if (gateway?.Admits(request) == false || !request.IsHttps || request.Host.Value != host || request.QueryString.HasValue ||
                ((socket || mutation) && request.Headers.Origin.ToString() != origin) ||
                (mutation && !owner.MutationAllowed(request)))
            {
                response.StatusCode = 403;
                return;
            }
            if ((request.Path.StartsWithSegments("/api") && !request.Path.Equals("/api/session") ||
                request.Path.StartsWithSegments("/ws")) && !owner.Authorized(context, out _))
            {
                response.StatusCode = 401;
                return;
            }
            if (mutation &&
                context.GetEndpoint()?.Metadata.GetMetadata<ReviewBody>() != null)
                context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 32 * 1024;
            await next(context);
        });

        if (!hosted)
        {
            await SchedulePanel.MapAsync(app, directory, owner, store, models, session);
            app.MapGet("/schedules", Index);
            app.MapGet("/schedules/{id:guid}", Index);
            app.MapGet("/schedules/{id:guid}/runs/{run:guid}", Index);
        }
        app.MapGet("/api/session", owner.Bootstrap);
        app.MapPost("/api/session", owner.Pair);
        app.MapDelete("/api/session", owner.Logout);
        app.MapGet("/api/agents", () => models.Choices());
        app.MapGet("/api/agents/details", () => AgentDetails.List(models));
        app.MapGet("/api/editor/files", () => models.Notes?.Grant.Files ?? []);
        if (sessionProvider == null) app.MapGet("/api/models", () => models.Options);
        else
        {
            app.MapGet("/api/models", () => new[] { sessionProvider.Catalog(models.Options, readSample != null) });
            app.MapPost(unified ? "/api/provider" : sessionProvider.Google ? "/api/gemini" : "/api/ollama", (Delegate)((HttpContext context) => sessionProvider.Change(context, owner, transport)));
        }
        app.MapGet("/api/threads/{id:guid}/history", threads.History);
        app.MapGet("/api/threads", threads.List);
        app.MapPost("/api/threads", async (CreateRequest request, HttpContext context) =>
        {
            // Body binding can outlive the session checked by the middleware.
            if (!owner.Authorized(context, out var expiry))
                return Results.Unauthorized();
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
            return await threads.Create(request, expiry, admission.Token);
        });
        app.MapGet("/api/threads/{id:guid}/queue", threads.Queue);
        MapDecision("schedule", (id, token) => threads.ScheduleReview(id, null, token), threads.ScheduleReview);
        MapDecision("draft", threads.ReviewDraft, threads.DecideDraft);
        MapDecision("file", (id, token) => threads.FileReview(id, null, token), threads.FileReview);
        void MapDecision(string name, Func<Guid, CancellationToken, Task<IResult>> review,
            Func<Guid, DraftDecision, CancellationToken, Task<IResult>> decide)
        {
            app.MapPost("/api/threads/{id:guid}/" + name + "-review", async (Guid id, HttpContext context) =>
            {
                if (!owner.Authorized(context, out var expiry)) return Results.Unauthorized();
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
                var result = await review(id, admission.Token);
                return owner.Authorized(context, out _) ? result : Results.Unauthorized();
            });
            app.MapPost("/api/threads/{id:guid}/" + name + "-decision", async (Guid id, JsonElement body, HttpContext context) =>
            {
                if (!owner.Authorized(context, out var expiry)) return Results.Unauthorized();
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
                if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 3 ||
                    !body.TryGetProperty("run", out var run) || run.ValueKind != JsonValueKind.String || !run.TryGetGuid(out var proposal) ||
                    !body.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                    !body.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
                    return Results.BadRequest();
                var result = await decide(id, new(proposal, digest.GetString()!, action.GetString()!), admission.Token);
                return owner.Authorized(context, out _) ? result : Results.Unauthorized();
            });
        }
        MapPanel("review", (id, action, request, token) => threads.ReviewPanel(id).Handle(id, action, request, token));
        MapPanel("plan", threads.LinkedPanel);
        MapPanel("background", (id, action, request, token) => threads.Panel(id, true).Handle(id, action, request, token));
        void MapPanel(string path, Func<Guid, string, ReviewRequest?, CancellationToken, Task<IResult>> handle)
        {
            app.MapGet("/api/threads/{id:guid}/" + path, (Guid id, CancellationToken token) =>
                handle(id, "read", null, token));
            app.MapPost("/api/threads/{id:guid}/" + path + "/{action}", async (Guid id, string action, ReviewRequest request, HttpContext context) =>
            {
                if (!owner.Authorized(context, out var expiry))
                    return Results.Unauthorized();
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
                return await handle(id, action, request, admission.Token);
            }).WithMetadata(new ReviewBody());
        }
        void MapSnapshotAction(string action, Func<Guid, SnapshotRequest, CancellationToken, Task<IResult>> execute)
        {
            app.MapPost("/api/threads/{id:guid}/" + action, async (Guid id, SnapshotRequest request, HttpContext context) =>
            {
                if (!owner.Authorized(context, out var expiry))
                    return Results.Unauthorized();
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
                return await execute(id, request, admission.Token);
            });
        }
        MapSnapshotAction("drain", threads.Drain);
        MapSnapshotAction("recover", threads.Recover);
        app.MapMethods("/ws/{id:guid}", ["GET", "CONNECT"], async (HttpContext context, Guid id) =>
        {
            if (!context.WebSockets.IsWebSocketRequest || !owner.Authorized(context, out var expiry))
                return Results.BadRequest();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted, expiry);
            if (await threads.Find(id, stop.Token) is not { Kind: "chat", Archived: false } thread || thread.Model is { Configured: false })
                return Results.NotFound();
            using var revoked = SessionProvider.Managed(thread.Binding)
                ? sessionProvider!.Lifetime(id).Register(stop.Cancel) : default;
            var selected = models.Bindings[thread.Binding];
            using var retired = selected.Lifetime?.Token.Register(stop.Cancel);
            if (!threads.StillAuthorized(thread)) return Results.NotFound();
            await using var connection = await threads.Attach(thread, selected, stop.Token);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await SocketTransport.RunAsync(socket, connection, 32 * 1024, stop.Token, () => threads.StillAuthorized(thread),
                selected.Scope != null || selected.Destination != null ? ChatProjection.Project :
                models.Workspace?.HasBinding(thread.Binding) == true ? ChatProjection.Workspace :
                models.Notes?.Label == thread.Binding || thread.Binding is DraftPlanner.Label or CloudPlanner.Label or DirectoryProfile.Binding or Models.ListBinding or Models.PersonalBinding or ChecklistClient.Agent or Researcher.Label or SkillAuthor.Label or SkillProposal.Label ? ChatProjection.Project : null);
            return Results.Empty;
        });

        IResult Index() => Results.File(Path.Combine(root, "index.html"), "text/html");
        app.MapGet("/", Index);
        if (definitions != null)
        {
            app.MapGet("/agents", Index);
            app.MapGet("/settings/workspaces", Index);
            app.MapGet("/settings/skills", Index);
            app.MapGet("/settings/system", Index);
            app.MapGet("/api/system", () => new
            {
                container = containerCertificate != null,
                logs = operations.Enabled,
                telemetry = telemetry.Enabled
            });
        }
        if (unified) app.MapGet("/settings/providers", Index);
        app.MapGet("/starship.svg", () => Results.File(Path.Combine(root, "starship.svg"), "image/svg+xml"));
        app.MapGet("/favicon.ico", () => Results.NoContent());
        app.MapGet("/t/{id:guid}", Index);
        foreach (var pattern in new[] { "main-*.js", "worker-*.js", "styles-*.css" })
            foreach (var file in Directory.GetFiles(root, pattern))
                app.MapGet("/" + Path.GetFileName(file), () => Results.File(file,
                    file.EndsWith(".js") ? "text/javascript" : "text/css"));

        Console.WriteLine($"Open {origin} and use pairing.txt in the private directory.");
        try
        {
            await threads.StartWorkers(stopping);
            if (schedules == null) await app.RunAsync();
            else
            {
                await using (app)
                {
                    await app.StartAsync();
                    await schedules.StartAsync();
                    await app.WaitForShutdownAsync();
                }
            }
        }
        finally { await threads.Stop(); }

    }
}
internal sealed class ReviewBody;
