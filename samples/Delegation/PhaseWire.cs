using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static PhaseA;

// A reviewer provisions one private file outside all builds. Never create or
// truncate it here. Any write consumes approval, including a partial write.
internal sealed record PhaseApproval(string Build, string Model, string Slug, string Provider,
    Uri Proxy, DateTimeOffset Until, bool FreeRouteOnly, bool NoByokOrExtras,
    bool PostOnlyPlaceholder, bool NoDirectOrReplay);

internal sealed class PhaseLedger : IDisposable
{
    private readonly FileStream file;
    internal PhaseApproval Route { get; }
    private int attempts;

    internal static PhaseLedger Open()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Check(Path.IsPathFullyQualified(home));
        var ledger = new PhaseLedger(Path.Combine(home, ".agentfletch-phase-a"));
        try
        {
            foreach (var url in new[] { PhaseWire.Catalog, PhaseWire.Completion })
                Check(!HttpClient.DefaultProxy.IsBypassed(url) && HttpClient.DefaultProxy.GetProxy(url) == ledger.Route.Proxy);
            return ledger;
        }
        catch { ledger.Dispose(); throw; }
    }

    internal PhaseLedger(string path)
    {
        file = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Check(file.Length is > 0 and <= 4096 && !OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(file.SafeFileHandle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) == 0);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            Route = PhaseWire.Parse(bytes).Deserialize<PhaseApproval>()!;
            Check(Route.Build == Build && Route.Model == Model && Route.FreeRouteOnly && Route.NoByokOrExtras &&
                Route.PostOnlyPlaceholder && Route.NoDirectOrReplay && Route.Until > DateTimeOffset.UtcNow &&
                Route.Until <= DateTimeOffset.UtcNow.AddHours(1) && Route.Proxy.Scheme is "https" or "http" &&
                Route.Proxy.UserInfo == "" && Route.Proxy.PathAndQuery == "/" && Route.Proxy.Fragment == "" &&
                !string.IsNullOrWhiteSpace(Route.Provider) && Route.Provider.Length <= 128 && !Route.Provider.Any(char.IsControl) &&
                Route.Slug.Length is > 0 and <= 128 && Route.Slug.Split('/').All(part => part.Length > 0 && part is not ("." or "..")) &&
                Route.Slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.'));
            Write("consumed");
        }
        catch { file.Dispose(); throw; }
    }

    internal void Reserve(bool post)
    {
        Check(DateTimeOffset.UtcNow < Route.Until && attempts < 8 && attempts % 2 == (post ? 1 : 0));
        Write(post ? "POST 512" : "GET");
        attempts++;
    }

    internal void Write(string value)
    {
        file.Write(Encoding.UTF8.GetBytes("\n" + value));
        file.Flush(true);
    }

    public void Dispose() => file.Dispose();
}

internal sealed class PhaseWire(PhaseA phase, PhaseLedger ledger, PhaseFixture? fixture = null) : HttpMessageHandler
{
    internal static readonly Uri Catalog = new("https://openrouter.ai/api/v1/models");
    internal static readonly Uri Completion = new("https://openrouter.ai/api/v1/chat/completions");
    internal PhaseA Phase => phase;
    internal string Mode => fixture == null ? "openrouter-free" : "offline";
    internal string Stage = "setup";
    internal string Endpoint => ledger.Route.Slug;
    private readonly CancellationTokenSource shutdown = new();

    internal async Task Close()
    {
        shutdown.Cancel();
        try { await Settled; }
        catch { throw new InvalidDataException(); }
        finally { shutdown.Dispose(); }
    }
    internal string Credential { get; } = fixture != null ? "fixture-only" :
        Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? throw new InvalidOperationException();
    internal int Number { get; private set; }
    internal long Finish;
    internal int Fragments;
    internal Task Settled { get; private set; } = Task.CompletedTask;
    private bool stopped;
    private int active;

    internal static JsonElement Parse(ReadOnlySpan<byte> bytes) =>
        JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });

    internal static void CatalogCheck(JsonElement root)
    {
        var entry = root.GetProperty("data").EnumerateArray().Single(m => m.GetProperty("id").GetString() == Model);
        var supported = entry.GetProperty("supported_parameters").EnumerateArray().Select(p => p.GetString()).ToArray();
        Check(supported.Contains("tools") && supported.Contains("tool_choice") &&
            entry.GetProperty("context_length").GetInt32() >= 65536);
        var pricing = entry.GetProperty("pricing");
        Check(pricing.TryGetProperty("prompt", out _) && pricing.TryGetProperty("completion", out _));
        foreach (var p in pricing.EnumerateObject())
        {
            // Discount metadata is numeric. Never apply it to a nonzero price.
            if (p.Name == "discount" && p.Value.GetRawText() == "0") continue;
            Check(p.Name is "prompt" or "completion" or "request" or "image" or "audio" or "web_search"
                or "internal_reasoning" or "input_cache_read" or "input_cache_write");
            var price = p.Value.GetString()!;
            Check(price == "0" || price.StartsWith("0.", StringComparison.Ordinal) && price.Length > 2 &&
                price[2..].All(c => c == '0'));
        }
    }

    internal byte[] Prepare(byte[] body)
    {
        Check(body.Length <= 32768);
        var root = Parse(body);
        foreach (var key in root.EnumerateObject())
            Check(key.Name is "model" or "messages" or "tools" or "stream" or "stream_options" || key.Name == "tool_choice" && Number >= 3 && key.Value.ValueEquals("auto"));
        Check(root.GetProperty("model").ValueEquals(Model) && root.GetProperty("stream").GetBoolean());
        var stream = root.GetProperty("stream_options").EnumerateObject().Single();
        Check(stream.Name == "include_usage" && stream.Value.GetBoolean());
        var messages = root.GetProperty("messages");
        Check(messages.GetArrayLength() == (Number is 2 or 4 ? 3 : 1));
        Check(messages[0].GetProperty("role").ValueEquals("user"));
        foreach (var message in messages.EnumerateArray())
        {
            foreach (var field in message.EnumerateObject())
                Check(field.Name is "role" or "content" || Number == 4 &&
                    (message.GetProperty("role").ValueEquals("assistant") && field.Name == "tool_calls" ||
                     message.GetProperty("role").ValueEquals("tool") && field.Name == "tool_call_id"));
            if (message.TryGetProperty("content", out var content))
                Check(content.ValueKind is JsonValueKind.Null or JsonValueKind.String);
        }
        if (Number <= 2)
        {
            Check(!root.TryGetProperty("tools", out _) && messages[0].GetProperty("content").GetString()!.Contains(phase.Reference));
            if (Number == 2)
                Check(messages[1].GetProperty("content").GetString()!.Contains(phase.Reference) &&
                    messages[1].GetProperty("role").ValueEquals("assistant") && messages[2].GetProperty("role").ValueEquals("user")
                    && !messages[2].GetProperty("content").GetString()!.Contains(phase.Reference));
        }
        else
        {
            var tool = root.GetProperty("tools").EnumerateArray().Single();
            var definition = tool.GetProperty("function");
            Check(tool.EnumerateObject().Count() == 2 && tool.GetProperty("type").ValueEquals("function") &&
                definition.GetProperty("name").ValueEquals(Tool) &&
                definition.EnumerateObject().All(field => field.Name is "name" or "description" or "parameters"));
            if (Number == 4)
            {
                var call = messages[1].GetProperty("tool_calls").EnumerateArray().Single();
                var function = call.GetProperty("function");
                Check(phase.Code != null && call.GetProperty("type").ValueEquals("function") && messages[1].GetProperty("role").ValueEquals("assistant") &&
                    call.GetProperty("id").GetString() == phase.CallId && function.GetProperty("name").ValueEquals(Tool) &&
                    messages[2].GetProperty("role").ValueEquals("tool") && messages[2].GetProperty("tool_call_id").GetString() == phase.CallId &&
                    messages[2].GetProperty("content").GetString() == JsonSerializer.Serialize(phase.Code));
                Argument(Parse(Encoding.UTF8.GetBytes(function.GetProperty("arguments").GetString()!)));
            }
        }
        var json = JsonNode.Parse(body)!.AsObject();
        json.Add("max_completion_tokens", 512);
        json.Add("provider", JsonSerializer.SerializeToNode(new
        {
            only = new[] { ledger.Route.Slug },
            max_price = new { prompt = 0, completion = 0, request = 0 },
            allow_fallbacks = false,
            require_parameters = true
        }));
        var final = JsonSerializer.SerializeToUtf8Bytes(json);
        Check(final.Length <= 32768 && JsonNode.DeepEquals(json, JsonNode.Parse(final)));
        return final;
    }

    // A fresh HTTP/1.1 connection per reservation. Refuse a second dial even
    // when the runtime retries below HttpMessageHandler.SendAsync.
    internal static HttpMessageInvoker Transport(Uri target, bool local)
    {
        int dials = 0;
        return new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = !local,
            Proxy = local ? null : new WebProxy(target, false),
            ConnectCallback = async (context, token) =>
            {
                Check(Interlocked.Increment(ref dials) == 1 && context.DnsEndPoint.Host == target.Host &&
                    context.DnsEndPoint.Port == target.Port && (!local || target.Host == "127.0.0.1"));
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        });
    }

    private async Task<HttpResponseMessage> Send(bool post, byte[]? body, CancellationToken token)
    {
        var url = post ? Completion : Catalog;
        if (fixture != null) url = new Uri(fixture.Address, url.AbsolutePath);
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.ConnectionClose = true;
        if (post)
        {
            request.Headers.Authorization = new("Bearer", Credential);
            request.Content = new ByteArrayContent(body!);
            request.Content.Headers.ContentType = new("application/json");
        }
        ledger.Reserve(post);
        var transport = Transport(fixture?.Address ?? ledger.Route.Proxy, fixture != null);
        try
        {
            var response = await transport.SendAsync(request, token);
            response.Content = new OwnedBody(response.Content, transport);
            return response;
        }
        catch { transport.Dispose(); throw; }
    }

    private sealed class OwnedBody(HttpContent source, IDisposable transport) : HttpContent
    {
        internal string? Media => source.Headers.ContentType?.MediaType;
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => source.ReadAsStreamAsync(token);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { source.Dispose(); transport.Dispose(); }
            base.Dispose(disposing);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Check(Interlocked.Exchange(ref active, 1) == 0 && !stopped && Settled.IsCompletedSuccessfully &&
            request.Method == HttpMethod.Post && request.RequestUri?.OriginalString == "https://openrouter.ai:443/api/v1/chat/completions" && ++Number <= 4);
        stopped = true;
        Stage = "outbound-validation";
        var body = Prepare(await request.Content!.ReadAsByteArrayAsync(token));
        Stage = "catalog";
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var catalog = await Send(false, null, timeout.Token);
            Check(catalog.StatusCode == HttpStatusCode.OK && ((OwnedBody)catalog.Content).Media == "application/json");
            using var stream = await catalog.Content.ReadAsStreamAsync(timeout.Token);
            using var data = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) != 0)
            {
                Check(data.Length + read <= 16 * 1024 * 1024);
                data.Write(buffer, 0, read);
            }
            CatalogCheck(Parse(data.ToArray()));
        }
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        HttpResponseMessage? upstream = null;
        try
        {
            var start = Stopwatch.GetTimestamp();
            Stage = "transport";
            upstream = await Send(true, body, deadline.Token);
            if (upstream.StatusCode != HttpStatusCode.OK)
                Stage = upstream.StatusCode switch
                {
                    HttpStatusCode.PaymentRequired => "credit",
                    HttpStatusCode.TooManyRequests => "rate-limit",
                    _ => "provider-http"
                };
            Check(upstream.StatusCode == HttpStatusCode.OK && ((OwnedBody)upstream.Content).Media == "text/event-stream");
            Stage = "response-validation";
            var reader = new PhaseStream(this, ledger, start);
            Settled = reader.Pump(upstream, deadline);
            if (Number > 2) await Settled;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(reader.Output) };
            response.Content.Headers.ContentType = new("text/event-stream");
            stopped = false;
            Volatile.Write(ref active, 0);
            return response;
        }
        catch { upstream?.Dispose(); deadline.Dispose(); throw; }
    }
}
