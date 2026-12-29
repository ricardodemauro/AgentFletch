using System.Net;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ProviderFixture")]

await WebEntry.Run(args, ProviderClient.Transport);

internal static class WebEntry
{
    internal static async Task Run(string[] args, Func<HttpMessageHandler> transport, bool offlineFixture = false)
    {
        if (args.Length is < 1 or > 2 || !Path.IsPathFullyQualified(args[0]))
            throw new ArgumentException("Supply an absolute private data directory and optional port.");
        var directory = Path.GetFullPath(args[0]);
        var initialize = args is [_, "--init-preview"];
        var restricted = PrivatePreview.Requested;
        if (initialize && !restricted) throw new InvalidOperationException("Missing private preview configuration.");
        var port = args.Length == 2 && !initialize ? int.Parse(args[1]) : 7246;
        if (port is < 1024 or > 65535 || directory.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a dedicated directory outside the application and a port above 1023.");

        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (restricted && !initialize && !Directory.Exists(directory))
            throw new InvalidDataException("Preview was not initialized.");
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, ownerOnly);
            if (restricted && (File.GetUnixFileMode(directory) & ~ownerOnly) != 0)
                throw new InvalidDataException("Preview requires an owner-only directory.");
        }
        if (new DirectoryInfo(directory).LinkTarget != null ||
            new FileInfo(Path.Combine(directory, "owner.lock")).LinkTarget != null)
            throw new ArgumentException("Use a private directory without links.");
        var mode = initialize ? FileMode.CreateNew : restricted ? FileMode.Open : FileMode.OpenOrCreate;
        using var exclusive = new FileStream(Path.Combine(directory, "owner.lock"), mode,
            FileAccess.ReadWrite, FileShare.None);
        var preview = await PrivatePreview.Open(directory, exclusive, initialize, offlineFixture);
        if (initialize) return;
        var host = preview?.Origin["https://".Length..] ?? $"localhost:{port}";
        var origin = $"https://{host}";
        var store = await SqliteAgentStore.OpenAsync(directory);
        var owner = new Owner(directory);
        owner.Reset();


        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 1024;
            options.Listen(IPAddress.Loopback, port, listener => listener.UseHttps());
        });
        var app = builder.Build();
        var stopping = app.Lifetime.ApplicationStopping;
        using var deadline = new CancellationTokenSource();
        using var shutdown = deadline.Token.Register(app.Lifetime.StopApplication);
        if (preview != null)
        {
            var remaining = preview.Remaining;
            if (remaining <= TimeSpan.Zero) throw new InvalidOperationException();
            deadline.CancelAfter(remaining);
        }
        var models = new Models(store, directory, transport, preview, deadline.Token);
        var threads = new Conversations(store, models, directory, stopping);
        if (preview != null && await threads.Find(preview.Root, stopping) is not { Binding: Models.ListBinding })
            throw new InvalidDataException("Preview root unavailable.");
        await threads.InspectStartupAsync();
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
            if ((preview != null && !preview.Admits(request)) || !request.IsHttps || request.Host.Value != host || request.QueryString.HasValue ||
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
            if (mutation && request.Path.StartsWithSegments("/api/threads") &&
                context.GetEndpoint()?.Metadata.GetMetadata<ReviewBody>() != null)
                context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 32 * 1024;
            await next(context);
        });

        app.MapGet("/api/session", owner.Bootstrap);
        app.MapPost("/api/session", owner.Pair);
        app.MapDelete("/api/session", owner.Logout);
        app.MapGet("/api/agents", () => models.Agents);
        app.MapGet("/api/models", () => models.Options);
        app.MapGet("/api/threads/{id:guid}/history", threads.History);
        app.MapGet("/api/threads", threads.List);
        if (preview == null) app.MapPost("/api/threads", threads.Create);
        app.MapGet("/api/threads/{id:guid}/queue", threads.Queue);
        if (preview == null)
        {
            MapPanel("review", threads.Coordinator.Handle);
            MapPanel("plan", threads.Planner.Handle);
            MapPanel("background", threads.Background.Handle);
        }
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
            if (await threads.Find(id, stop.Token) is not { Kind: "chat" } thread || thread.Model is { Configured: false })
                return Results.NotFound();
            await using var connection = await threads.Attach(thread, stop.Token);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await SocketTransport.RunAsync(socket, connection, 32 * 1024, stop.Token, () => threads.StillAuthorized(thread),
                thread.Binding is DirectoryProfile.Binding or Models.ListBinding or ChecklistClient.Agent ? ChatProjection.Project : null);
            return Results.Empty;
        });

        IResult Index() => Results.File(Path.Combine(root, "index.html"), "text/html");
        app.MapGet("/", Index);
        app.MapGet("/favicon.ico", () => Results.NoContent());
        app.MapGet("/t/{id:guid}", Index);
        foreach (var pattern in new[] { "main-*.js", "styles-*.css" })
            foreach (var file in Directory.GetFiles(root, pattern))
                app.MapGet("/" + Path.GetFileName(file), () => Results.File(file,
                    file.EndsWith(".js") ? "text/javascript" : "text/css"));

        Console.WriteLine($"Open {origin} and use pairing.txt in the private directory.");
        try
        {
            if (preview == null) await threads.Background.StartWorker(stopping);
            await app.RunAsync();
        }
        finally { await threads.Stop(); }

    }
}
internal sealed class ReviewBody;
