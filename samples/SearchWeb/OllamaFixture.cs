using System.Net;
using System.Text;
using System.Text.Json;
using AgentFletch;
using Media = OllamaSearchTool.Media;

// Terminal handler with no network transport. The same fixture drives the runner.
internal sealed class OllamaFixture(string query) : HttpMessageHandler
{
    public int Calls { get; private set; }
    private bool Bound { get; init; }
    private HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    private string? ContentType { get; set; } = "application/json";
    private string Body { get; set; } = """
        {"results":[{"title":"Synthetic guide","url":"https://example.org/guide?canary=1#private","content":"Fixture only"}]}
        """;
    private int ExpectedLimit { get; set; } = 3;
    private Exception? Failure { get; set; }
    private bool WaitForCancellation { get; set; }
    private TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
        var root = body.RootElement;
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://ollama.com/api/web_search" ||
            request.Headers.Accept.ToString() != "application/json" ||
            request.Headers.Authorization?.ToString() != (Bound ? "Bearer fixture-only" : null) || request.Content.Headers.ContentType?.MediaType != "application/json" ||
            root.EnumerateObject().Count() != 2 || root.GetProperty("query").GetString() != query ||
            root.GetProperty("max_results").GetInt32() != ExpectedLimit)
            throw new InvalidOperationException("Unexpected search request.");
        if (Failure != null)
            throw Failure;
        if (WaitForCancellation)
        {
            Started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(Body));
        if (ContentType != null) content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
        return new(Status) { Content = content };
    }

    private static async Task VerifyBinding(string query)
    {
        var context = new ToolContext(Guid.NewGuid(), Guid.NewGuid(), "binding");
        int reads = 0;
        var fixture = new OllamaFixture(query) { Bound = true };
        using var tool = new OllamaSearchTool(query, new OllamaRetrieval.Binding(fixture, () =>
        {
            reads++;
            return "fixture-only";
        }));
        var result = await tool.ExecuteAsync(new(query, 3), context, default);
        if (result.Hits.Single().Url != "https://example.org/guide") throw new InvalidDataException();
        try
        {
            await tool.ExecuteAsync(new(query, 3), context, default);
            throw new Exception("Repeated dispatch accepted");
        }
        catch (InvalidDataException) { }
        foreach (var (url, text, limit) in new[] { ("https://example.org/api/web_search", query, 3),
            (OllamaSearchTool.Endpoint, "other", 3), (OllamaSearchTool.Endpoint, query, 2) })
        {
            using var client = new HttpMessageInvoker(new OllamaRetrieval.Binding(fixture, () =>
            {
                reads++;
                return "fixture-only";
            }));
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { query = text, max_results = limit })
            };
            try
            {
                using var response = await client.SendAsync(request, default);
                throw new Exception("Unexpected destination or query accepted");
            }
            catch (InvalidDataException) { }
        }
        if (fixture.Calls != 1 || reads != 1) throw new InvalidDataException();

        const string candidate = "https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/overview";
        if (!OllamaRetrieval.Documentation(candidate) ||
            OllamaRetrieval.Documentation(candidate.Replace(".com/", ".com.invalid/")) ||
            OllamaRetrieval.Documentation(candidate + "?secret") || OllamaRetrieval.Documentation(candidate + "/../other"))
            throw new InvalidDataException();

        if (!OperatingSystem.IsLinux()) return;
        string path = Path.GetTempFileName();
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var now = DateTimeOffset.UtcNow;
            var approval = new RetrievalApproval(OllamaRetrieval.Build, new Uri("http://proxy.invalid:8080"), now.AddMinutes(1), query, true);
            foreach (var invalid in new[] { approval with { Build = "wrong" }, approval with { BillingReviewed = false },
                approval with { Until = now }, approval with { Query = "other" } })
            {
                File.WriteAllText(path, JsonSerializer.Serialize(invalid));
                try { OllamaRetrieval.Consume(path, now); throw new Exception("Invalid approval accepted"); }
                catch (InvalidDataException) { }
            }
            File.WriteAllText(path, JsonSerializer.Serialize(approval));
            if (OllamaRetrieval.Consume(path, now) != approval) throw new InvalidDataException();
            try { OllamaRetrieval.Consume(path, now); throw new Exception("Approval reused"); }
            catch (JsonException) { }
        }
        finally { File.Delete(path); }
    }

    public static async Task VerifyAsync(string query)
    {
        await VerifyBinding(query);
        // Inspect the production route without sending anything.
        var proxy = new Uri("http://proxy.invalid:8080");
        using var route = OllamaSearchTool.ManagedHandler(proxy);
        var destination = new Uri("https://ollama.com/api/web_search");
        if (!route.UseProxy || route.Proxy == null || route.Proxy.IsBypassed(destination) ||
            route.Proxy.GetProxy(destination) != proxy || route.AllowAutoRedirect || route.UseCookies ||
            route.SslOptions.RemoteCertificateValidationCallback != null)
            throw new InvalidOperationException("Unexpected managed routing.");

        foreach (var invalid in new[] { "file:///tmp", "http://user@proxy.invalid", "https://proxy.invalid/path" })
        {
            try
            {
                using var unexpected = OllamaSearchTool.ManagedHandler(new Uri(invalid));
                throw new InvalidOperationException("Unsafe proxy accepted.");
            }
            catch (ArgumentException) { }
        }

        var fixture = new OllamaFixture(query) { ExpectedLimit = 1 };
        Media? observed = null;
        using var tool = new OllamaSearchTool(query, fixture, media => observed = media);
        var context = new ToolContext(Guid.NewGuid(), Guid.NewGuid(), "fixture");
        var input = new SearchInput(query, 1);
        foreach (var invalid in new[] { new SearchInput("other", 1), new(query, 0), new(query, 4) })
            if ((await tool.ExecuteAsync(invalid, context, default)).Error == null || fixture.Calls != 0)
                throw new InvalidOperationException("Invalid input reached HTTP.");

        var result = await tool.ExecuteAsync(input, context, default);
        if (result.Hits.Single() != new Hit("Synthetic guide", "https://example.org/guide", "Fixture only"))
            throw new InvalidOperationException("Unexpected mapping.");

        async Task Reject(HttpStatusCode status, string body, string expected)
        {
            fixture.Status = status;
            fixture.Body = body;
            int before = fixture.Calls;
            var reply = await tool.ExecuteAsync(input, context, default);
            if (reply.Hits.Length != 0 || reply.Error != expected || fixture.Calls != before + 1)
                throw new InvalidOperationException("Unexpected failure or retry.");
        }

        var valid = fixture.Body;
        foreach (var (type, expected) in new (string?, Media)[] {
            (null, Media.Missing), ("application/problem+JSON", Media.PlusJson),
            ("Text/Plain; charset=utf-8", Media.PlainText), ("text/html", Media.Html),
            ("application/canary", Media.Other), ("invalid canary", Media.Other) })
        {
            observed = null;
            fixture.ContentType = type;
            await Reject(HttpStatusCode.OK, valid, "Invalid search response");
            if (observed != expected) throw new InvalidDataException();
        }
        fixture.ContentType = "Application/JSON; charset=utf-8";
        if ((await tool.ExecuteAsync(input, context, default)).Hits.Length != 1 || observed != Media.Json)
            throw new InvalidDataException();
        fixture.Failure = new TaskCanceledException("canary");
        await Reject(HttpStatusCode.OK, "", "Search timed out");
        fixture.Failure = new HttpRequestException("canary");
        await Reject(HttpStatusCode.OK, "", "Search request or response failed");
        fixture.Failure = null;
        await Reject(HttpStatusCode.Redirect, "canary", "Unexpected search status");
        await Reject(HttpStatusCode.Unauthorized, "canary", "Search authorization failed");
        await Reject(HttpStatusCode.TooManyRequests, "canary", "Search rate limited");
        await Reject(HttpStatusCode.OK, "{", "Search request or response failed");
        await Reject(HttpStatusCode.OK, new string('x', 32769), "Search output too large");
        await Reject(HttpStatusCode.OK, """{"results":[]}""", "No results");
        await Reject(HttpStatusCode.OK, """{"results":null}""", "No results");
        await Reject(HttpStatusCode.OK, "null", "Invalid search results");
        await Reject(HttpStatusCode.OK, "{}", "Search request or response failed");
        await Reject(HttpStatusCode.OK, """{"results":[{}]}""", "Search request or response failed");
        await Reject(HttpStatusCode.OK, """{"results":[{"title":"Doc","url":null,"content":"test"}]}""", "Search request or response failed");
        await Reject(HttpStatusCode.OK, """{"results":[null]}""", "Invalid search results");
        await Reject(HttpStatusCode.OK, """{"results":[],"results":[]}""", "Search request or response failed");
        static string Rows(string url, int count = 1) => JsonSerializer.Serialize(new
        {
            results = Enumerable.Repeat(new { title = new string('x', 200), url, content = new string('y', 400) }, count)
        });
        foreach (var url in new[] { "file:///canary", "https://user@example.org", "https://example.org:443/",
                     "https://example.org/\u202Ecanary" })
            await Reject(HttpStatusCode.OK, Rows(url), "Invalid search results");
        await Reject(HttpStatusCode.OK, Rows("https://example.org", 2), "Invalid search results");
        fixture.Body = Rows("https://example.org");
        var hit = (await tool.ExecuteAsync(input, context, default)).Hits.Single();
        if (hit.Title.Length != 160 || hit.Snippet.Length != 320)
            throw new InvalidOperationException("Unexpected title or snippet size.");

        fixture.WaitForCancellation = true;
        using var stop = new CancellationTokenSource();
        var pending = tool.ExecuteAsync(input, context, stop.Token).AsTask();
        await fixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Caller cancellation was lost.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("PASS: offline Ollama routing, request, mapping, limits, failures and cancellation");
    }
}
