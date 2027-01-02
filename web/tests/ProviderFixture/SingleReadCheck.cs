using System.Net;
using System.Text.Json;
using AgentFletch;
using AgentFletch.IntegrationTests;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

internal static class SingleReadCheck
{
    internal const string FileText = "The demo opens on Tuesday.\n";
    internal const string Instructions = "Read README.md once. Cite the source.";
    internal const string Question = "When does the demo open?";
    private const string Tag = LoopbackOllama.Model;
    private static readonly string Digest = new('a', 64);
    private const string Answer = "Tuesday (README.md, line 1).";

    private static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"Single-read check failed at line {line}.");
    }

    internal static async Task<WebApplication> Listen(RequestDelegate receiver)
    {
        // No launch settings, inherited listeners or redirect destinations.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 11434));
        var app = builder.Build();
        app.Run(receiver);
        await app.StartAsync(); // Port already occupied? Do not make even an inventory request.
        Require(app.Urls.ToArray() is ["http://127.0.0.1:11434"]);
        return app;
    }

    internal static async Task Verify()
    {
        RequestDelegate? handler = null;
        await using var app = await Listen(ctx => handler!(ctx));
        foreach (var scenario in new[] { "success", "inventory", "redirect", "wrong-model", "wrong-path",
            "ambiguous", "duplicate", "revoke", "replace", "expire", "archive", "cancel", "logout", "repeat", "lost", "late-drift" })
        {
            var home = Directory.CreateTempSubdirectory();
            try { Console.WriteLine(scenario); await Run(scenario, home.FullName, receiver => handler = receiver); }
            finally { home.Delete(true); }
        }
        await app.StopAsync();
    }

    private static async Task Run(string scenario, string home, Action<RequestDelegate> register)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var clock = new ScheduleProbes.ManualClock(DateTimeOffset.UtcNow);
        var settings = new SessionProvider(true);
        var owner = new Owner(home, true, settings);
        owner.Reset();
        var pairing = new DefaultHttpContext();
        owner.Bootstrap(pairing);
        owner.Pair(pairing, new(File.ReadAllText(Path.Join(home, "pairing.txt")).Trim()));
        using var cancel = new CancellationTokenSource();
        var request = new DefaultHttpContext { RequestAborted = cancel.Token };
        request.Request.Headers.Cookie = string.Join("; ", pairing.Response.Headers.SetCookie.Select(v => v!.Split(';')[0]));
        request.Request.Headers["X-XSRF-TOKEN"] = request.Request.Cookies["__Host-XSRF-TOKEN"];
        Require(owner.Authorized(request, out var session));
        var store = await SqliteAgentStore.OpenAsync(home, default);
        var row = await store.CreateAgentAsync("Verifier", SingleReadCheck.Instructions, SingleRead.Profile,
            new("manual", ["read_file"], []), default);
        var root = Path.Join(home, "manual");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Join(root, "README.md");
        File.WriteAllText(file, SingleReadCheck.FileText);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        int inventory = 0, bodies = 0, unexpected = 0;
        JsonElement declaration = default;
        bool valid = true;
        register(async ctx =>
        {
            var req = ctx.Request;
            if (req.Host.Value != "127.0.0.1:11434" || req.QueryString.HasValue ||
                req.Headers.Keys.Any(k => k is not ("Host" or "Content-Type" or "Content-Length")))
                Interlocked.Increment(ref unexpected);
            if (req is { Method: "GET", Path.Value: "/api/tags" })
            {
                var number = Interlocked.Increment(ref inventory);
                // Enable, then runner, post-connect and pre-release inventory per exchange.
                if (number == 6)
                {
                    switch (scenario)
                    {
                        case "revoke": settings.Clear(); break;
                        case "replace": File.Move(file, file + ".old"); File.Copy(file + ".old", file); break;
                        case "expire": clock.Advance(TimeSpan.FromMinutes(2), deliver: false); break;
                        case "archive": await store.ArchiveAgentAsync(row.Id, row.Binding, default); break;
                        case "cancel": cancel.Cancel(); break;
                    }
                }
                var digest = (number, scenario) is (6, "inventory") or (7, "late-drift") ? new string('b', 64) : Digest;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    models = new[] { new { name = Tag, model = Tag,
                    size = 100, digest, details = new { format = "gguf", family = "llama" } } }
                });
                return;
            }
            if (req is not { Method: "POST", Path.Value: "/v1/chat/completions" })
            {
                Interlocked.Increment(ref unexpected);
                ctx.Response.StatusCode = 403;
                return;
            }
            using var json = await JsonDocument.ParseAsync(req.Body);
            var n = Interlocked.Increment(ref bodies);
            var payload = json.RootElement;
            var messages = payload.GetProperty("messages");
            var tools = payload.GetProperty("tools");
            if (n == 1) declaration = tools[0].GetProperty("function").Clone();
            valid &= n <= 2 && payload.EnumerateObject().Count() == 5 && payload.GetProperty("model").ValueEquals(Tag) &&
                !payload.GetProperty("stream").GetBoolean() && payload.GetProperty("max_completion_tokens").GetInt32() == 512 &&
                tools.GetArrayLength() == 1 && tools[0].GetProperty("function").GetProperty("name").ValueEquals("read_file") &&
                messages.GetArrayLength() == 2 * n && messages[0].GetProperty("content").ValueEquals(
                    new AgentIdentity(row.Id.ToString("N"), row.Name).Compose(row.Instructions)) &&
                messages[1].GetProperty("content").ValueEquals(SingleReadCheck.Question);
            if (n == 2)
            {
                valid &= messages[2].GetProperty("tool_calls")[0].GetProperty("id").ValueEquals("r1") &&
                    messages[3].GetProperty("tool_call_id").ValueEquals("r1") &&
                    messages[3].GetProperty("content").GetString()!.Contains(SingleReadCheck.FileText.Trim());
                if (scenario == "lost") { ctx.Abort(); return; }
                if (scenario == "logout") owner.Logout(request);
            }
            if (scenario == "redirect") { ctx.Response.Redirect("/other", false, true); return; }
            await Respond(ctx, scenario, n);
        });

        var revision = JsonSerializer.SerializeToElement(settings.Catalog(
            [new(LoopbackOllama.Route, "Ollama", Tag, "Local", false)])).GetProperty("revision").GetGuid();
        request.Request.ContentType = "application/json";
        request.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = "enable",
            revision,
            route = LoopbackOllama.Route,
            digest = Digest,
            consent = true
        }));
        await settings.Change(request, owner, () => throw new InvalidOperationException());
        using var ticket = new ReadTicket(owner, request, settings, store, row, root, clock, Question, FileText);
        var review = ticket.Pending;
        async Task Denied(HttpContext caller, ReadTicket.Review submitted, bool approve)
        {
            try { await ticket.Approve(caller, submitted, approve); }
            catch (UnauthorizedAccessException) { return; }
            throw new InvalidOperationException();
        }
        await Denied(request, review with { Prompt = "Replace" }, true);
        await Denied(request, review with { Nonce = Guid.NewGuid() }, true);
        await Denied(new DefaultHttpContext(), review, true);
        await Denied(request, review, false);
        var xsrf = request.Request.Headers["X-XSRF-TOKEN"];
        request.Request.Headers.Remove("X-XSRF-TOKEN");
        await Denied(request, review, true);
        request.Request.Headers["X-XSRF-TOKEN"] = xsrf;
        Require(inventory == 1 && bodies == 0);
        var run = await ticket.Approve(request, review, true);
        await Denied(request, review, true);
        var reopened = await SqliteAgentStore.OpenExistingAsync(home, default);
        var state = await reopened.ReadAsync(run.Run.ThreadId, default);
        Require(state.Runs is [var durable] && durable.Id == run.Run.Id && state.Thread.ActiveRunId == null &&
            state.PendingInputs.IsEmpty && unexpected == 0 && valid);
        bool success = scenario == "success";
        bool noRead = scenario is "wrong-path" or "wrong-model" or "redirect" or "duplicate" or "ambiguous";
        Require((run.Run.Status == RunStatus.Completed) == success);
        if (scenario == "cancel") Require(run.Run.Status == RunStatus.Cancelled);
        if (scenario == "lost") Require(run.Run is { Status: RunStatus.Failed, Failure: RunFailure.Model });
        Require(state.Messages.SelectMany(m => m.Content).OfType<TextBlock>().Any(b => b.Text == Answer) == success);
        Require(noRead ? state.Invocations.IsEmpty : state.Invocations is
            [{ Status: InvocationStatus.Succeeded, Call.CallId: "r1", Result: { CallId: "r1", IsError: false } } receipt]
            && receipt.RunId == run.Run.Id && receipt.Result.Text.Contains(review.Digest));
        Require(inventory == (noRead ? 3 : scenario is "success" or "late-drift" ? 7 : 6) &&
            bodies == (scenario is "success" or "repeat" or "logout" or "lost" or "late-drift" ? 2 : 1));
        owner.Reset();
        if (success) await LocalHistoryCheck.Verify(home, root);
        if (success) await SharedReadCheck.Verify(home, root, row, declaration);
    }

    internal static async Task Respond(HttpContext ctx, string scenario, int n)
    {
        var arguments = scenario switch
        {
            "wrong-path" => """{"path":"../README.md"}""",
            "duplicate" => """{"path":"README.md","path":"README.md"}""",
            _ => """{"path":"README.md"}"""
        };
        var call = new { id = "r1", type = "function", function = new { name = "read_file", arguments } };
        var read = n == 1 || scenario == "repeat";
        object message = read ? new { role = "assistant", content = "", tool_calls = new[] { call } }
            : new { role = "assistant", content = scenario == "manifest" ? "Friday (README.md, line 1)." : Answer };
        var response = new Dictionary<string, object>
        {
            ["model"] = scenario == "wrong-model" ? "other" : Tag,
            ["choices"] = new[] { new { index = 0, finish_reason = read ? "tool_calls" : "stop", message } }
        };
        if (scenario == "ambiguous") response.Add("error", new { code = "failed" });
        await ctx.Response.WriteAsJsonAsync(response);
    }
}
