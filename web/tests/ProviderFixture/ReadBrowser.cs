using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;

// Only this test executable installs the routes, after acquiring the fake daemon port.
internal sealed class ReadBrowser(string home, string scenario)
{
    private WebApplication _receiver = null!;
    private int _calls;
    private int _checks;

    internal static async Task Run(string home, string port, string scenario)
    {
        if (scenario is not ("manifest" or "owner" or "owner-hold" or "success" or "lost" or "hold" or "blocked" or "expire" or "wrong-model") ||
            !Path.IsPathFullyQualified(home) || Path.GetFileName(home) != (scenario == "manifest" ? ".agentfletch-demo" : "synthetic-read") ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_AGENTS") != null ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_EXPORT") != null ||
            Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_LINK") != null)
            throw new InvalidOperationException();
        if (scenario == "manifest")
            Linux.RequirePrivateDirectory(home, Linux.PrivateRoot(Path.GetDirectoryName(home)!));
        else Linux.PrivateRoot(home);
        var browser = new ReadBrowser(home, scenario);
        await using var receiver = await SingleReadCheck.Listen(browser.Receive);
        if (scenario == "manifest")
        {
            await WebEntry.Run(["--workspace", home, port], () => new HostedReceiver(scenario));
            return;
        }
        if (scenario is "owner" or "owner-hold")
        {
            await WebEntry.Run(["--review-reader", "11111111111111111111111111111111", home, port],
                () => new HostedReceiver(scenario));
            return;
        }
        browser._receiver = receiver;
        await WebEntry.Run(["--loopback", home, port], () => throw new InvalidOperationException(),
            readSample: browser.Map);
    }

    // Terminal handler only. Use the ordinary startup, session, adapter, and
    // serializer. No path from this handler to a socket or a live account.
    private sealed class HostedReceiver(string scenario) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (scenario == "manifest" && request.RequestUri!.OriginalString == "https://ollama.com/v1/chat/completions")
                return await CloudReadReceiver.Reply(request, token);
            Console.WriteLine("google request");
            if (request.Method != HttpMethod.Post || request.RequestUri!.OriginalString != Gemini.GenerationEndpoint(Gemini.Fast) ||
                request.Headers.GetValues("x-goog-api-key").Single() != "fixture-google-only")
                throw new InvalidDataException();
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var body = doc.RootElement;
            var messages = body.GetProperty("contents");
            var system = body.GetProperty("systemInstruction").GetProperty("parts").EnumerateArray().Single().GetProperty("text").GetString()!;
            using var identity = JsonDocument.Parse(system[system.IndexOf('{')..]);
            var id = identity.RootElement.GetProperty("id").GetString();
            var name = identity.RootElement.GetProperty("name").GetString();
            var second = messages.GetArrayLength() == 3;
            if (messages.GetArrayLength() is not (1 or 3) ||
                !messages[0].GetProperty("parts")[0].GetProperty("text").ValueEquals(SingleReadCheck.Question) ||
                !Guid.TryParseExact(id, "N", out var agent) || name is not ("Notebook" or "Manual reader" or "Guide reader") ||
                system != new AgentIdentity(agent.ToString("N"), name).Compose(SingleReadCheck.Instructions) ||
                second == body.TryGetProperty("tools", out var groups) ||
                body.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() != 512)
                throw new InvalidDataException();
            if (second)
            {
                if (body.ToString().Contains("Friday", StringComparison.Ordinal)) throw new InvalidDataException();
                var result = messages[2].GetProperty("parts")[0].GetProperty("functionResponse");
                if (!result.GetProperty("id").ValueEquals("manual1") ||
                    !result.GetProperty("response").GetProperty("output").GetString()!.Contains("Tuesday", StringComparison.Ordinal))
                    throw new InvalidDataException();
            }
            else
            {
                var tools = groups[0].GetProperty("functionDeclarations");
                if (groups.GetArrayLength() != 1 || tools.GetArrayLength() != 1 ||
                    !tools[0].GetProperty("name").ValueEquals("read_file")) throw new InvalidDataException();
            }
            if (!second && scenario == "owner-hold")
            {
                Console.WriteLine("sample waiting");
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                throw new InvalidDataException();
            }
            object part = second ? new { text = "Tuesday (README.md, line 1)." } :
                new { functionCall = new { name = "read_file", id = "manual1", args = new { path = "README.md" } }, thoughtSignature = "YWJj" };
            var response = new
            {
                modelVersion = Gemini.Fast,
                candidates = new[] { new { content = new { role = "model", parts = new[] { part } }, finishReason = "STOP" } }
            };
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + JsonSerializer.Serialize(response) + "\n\n", System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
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
                if (scenario == "manifest" && (json.ToString().Contains("Tuesday", StringComparison.Ordinal) ||
                    turn == 2 && !json.GetProperty("messages")[3].GetProperty("content").GetString()!.Contains("Friday", StringComparison.Ordinal)))
                    throw new InvalidDataException();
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
            await store.CreateAgentAsync("Verifier", SingleReadCheck.Instructions, SingleRead.Profile,
                new("manual", ["read_file"], []), stopping);
        if (row.ProfileId != SingleRead.Profile || row.ReadScope is not { Alias: "manual", Readers: ["read_file"], Skills: [] })
            throw new InvalidOperationException();
        models.Bindings.Add(row.Binding, new(row.Binding, row.Binding, null, null,
            DefinitionId: row.Id, Display: $"Synthetic Verifier · r{row.Revision}", Scope: row.ReadScope, ReadSample: true));

        new ReadApprovals(Path.Join(home, "manual"), null).Map(app, owner, settings, store, models, history,
            row, SingleReadCheck.Question, SingleReadCheck.FileText, scenario == "expire", () => Interlocked.Exchange(ref _calls, 0));
    }
}
