using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static PhaseA;

// A reviewer provisions one private file outside all builds. Never create or
// truncate it here. Any write consumes approval, including a partial write.
internal sealed record PhaseApproval(string Build, string Model, string Slug, string Provider,
    Uri Proxy, DateTimeOffset Until, decimal MaxUsd, string ReviewReference,
    bool NoApplicableByok, bool NoEnforcedExtras, bool ManagedHostPlaceholder, OllamaApproval? Evidence = null, string? TerminalBuild = null, bool Handoff = false, bool Diagnostic = false, bool Linked = false, bool Detached = false, bool Files = false, string? FileTask = null)
{
    internal bool IsOllama => Model is OllamaModel or OllamaPhase.Kimi;
    internal bool Pi => TerminalBuild != null;
    internal int MaxCompletion => Files || Detached ? 1536 : 512;
    internal int PostLimit => Files ? PhaseD.Limit(FileTask) : Linked ? 5 : Diagnostic ? 1 : Handoff ? 3 : Pi ? 2 : 4;
    internal decimal Prior => Files || Pi || Handoff || Linked || Detached ? 0m : OllamaPhase.Prior;
    internal bool Paid => Model == PaidModel;
    internal decimal Prompt => Paid ? 0.03m : 0m;
    internal decimal Completion => Paid ? 0.17m : 0m;
    internal decimal Reserve => Model == OllamaPhase.Kimi ? OllamaPhase.KimiReservation : IsOllama ? OllamaPhase.Reservation : Paid ? 0.005m : 0m;
    internal int Context => Paid ? 131072 : 262144;
    internal Uri Catalog => IsOllama ? new("https://ollama.com/api/tags") : new($"https://openrouter.ai/api/v1/models/{Model}/endpoints");
}

internal sealed class PhaseLedger : IDisposable
{
    private readonly FileStream file;
    internal PhaseApproval Route { get; }
    private int attempts;
    private int receipts, reads;
    private decimal reserved, spent;

    internal static PhaseLedger Open(string model, string? terminalBuild = null, bool handoff = false, bool diagnostic = false, bool linked = false, bool detached = false, bool files = false)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Check(Path.IsPathFullyQualified(home));
        var ledger = new PhaseLedger(Path.Combine(home, files ? ".agentfletch-phase-d" : detached ? ".agentfletch-phase-c3" : linked ? ".agentfletch-phase-c2" : diagnostic ? ".agentfletch-c1-probe" : handoff ? ".agentfletch-phase-c1" : terminalBuild == null ? ".agentfletch-phase-a" : ".agentfletch-phase-b"), model, terminalBuild, handoff, diagnostic, linked, detached, files);
        try
        {
            foreach (var url in new[] { ledger.Route.Catalog, ledger.Route.IsOllama ? OllamaPhase.Completion : PhaseWire.Completion })
                Check(!HttpClient.DefaultProxy.IsBypassed(url) && HttpClient.DefaultProxy.GetProxy(url) == ledger.Route.Proxy);
            return ledger;
        }
        catch { ledger.Dispose(); throw; }
    }

    internal PhaseLedger(string path, string model, string? terminalBuild = null, bool handoff = false, bool diagnostic = false, bool linked = false, bool detached = false, bool files = false)
    {
        file = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Check(file.Length is > 0 and <= 4096 && !OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(file.SafeFileHandle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) == 0);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            Route = PhaseWire.Parse(bytes).Deserialize<PhaseApproval>()!;
            Check((files || Route.FileTask == null) && Route.Files == files && (!files || Route.IsOllama && !Route.Pi && !handoff && !linked && !detached) &&
                Route.Detached == detached && (!detached || Route.IsOllama && !Route.Pi && !handoff && !linked) &&
                Route.Linked == linked && (!linked || Route.IsOllama && !Route.Pi && !handoff) &&
                Route.Diagnostic == diagnostic && (!diagnostic || handoff) && Route.Handoff == handoff && (!handoff || Route.IsOllama && !Route.Pi) &&
                Route.TerminalBuild == terminalBuild && (!Route.Pi || Route.IsOllama) &&
                Route.Build == Build && Route.Model == model && Route.MaxUsd == Route.Reserve * Route.PostLimit + (Route.IsOllama ? Route.Prior : 0m) &&
                (Route.IsOllama ? OllamaPhase.Approved(Route) : Route.ManagedHostPlaceholder &&
                (Route.Model, Route.Slug, Route.Provider) is (Model, "google-ai-studio", "Google AI Studio") or
                    (PaidModel, "coreweave/fp4", "CoreWeave")) &&
                !string.IsNullOrWhiteSpace(Route.ReviewReference) && Route.NoApplicableByok && Route.NoEnforcedExtras &&
                Route.Until > DateTimeOffset.UtcNow &&
                Route.Until <= DateTimeOffset.UtcNow.AddHours(1) && Route.Proxy.Scheme is "https" or "http" &&
                Route.Proxy.UserInfo == "" && Route.Proxy.PathAndQuery == "/" && Route.Proxy.Fragment == "");
            if (Route.IsOllama) reserved = Route.Evidence!.PriorReservedUsd!.Value;
            Write("consumed");
        }
        catch { file.Dispose(); throw; }
    }

    internal void Reserve(bool post)
    {
        Check(DateTimeOffset.UtcNow < Route.Until && attempts < 2 * Route.PostLimit && attempts % 2 == (post ? 1 : 0));
        Check(receipts == attempts / 2);
        if (post)
        {
            reserved += Route.Reserve;
            Check(reserved <= Route.MaxUsd);
            Write(FormattableString.Invariant($"POST {Route.MaxCompletion} usd={Route.Reserve} reserved={reserved}"));
        }
        else Write("GET");
        attempts++;
    }

    internal void AccountRead()
    {
        Check(Route.IsOllama && ++reads <= 2 * (1 + Route.PostLimit * OllamaPhase.Samples) && DateTimeOffset.UtcNow < Route.Until);
        Write("account-get");
    }

    internal void Settle(int number, long ms, int input, int output, decimal cost)
    {
        Check(number == receipts + 1 && attempts == 2 * number && cost >= 0 && cost <= Route.Reserve &&
            spent + cost <= reserved);
        spent += cost;
        if (Route.IsOllama)
        {
            var correlation = FormattableString.Invariant($"post={number} ms={ms} input={input} output={output} correlated_account_delta_usd={cost}");
            Write(correlation);
            receipts++;
            Console.WriteLine(correlation);
            return;
        }
        var report = FormattableString.Invariant($"post={number} ms={ms} input={input} output={output} cost={cost} spent={spent}");
        Write(report);
        receipts++;
        Console.WriteLine(report);
    }

    private void Write(string value)
    {
        file.Write(Encoding.UTF8.GetBytes("\n" + value));
        file.Flush(true);
    }

    public void Dispose() => file.Dispose();
}

internal sealed class PhaseWire(PhaseA phase, PhaseLedger ledger, PhaseFixture? fixture = null) : HttpMessageHandler
{
    internal bool IsOllama => ledger.Route.IsOllama;
    internal int Input, Output;
    private readonly OllamaPhase account = new(ledger.Route);
    internal string ModelId => ledger.Route.Model;
    internal static readonly Uri Completion = new("https://openrouter.ai/api/v1/chat/completions");
    internal PhaseA Phase => phase;
    internal string Mode => fixture != null ? "offline" : IsOllama ? "ollama" : ledger.Route.Paid ? "openrouter-capped" : "openrouter-free";
    internal string Stage = "setup";
    internal StreamGate StreamCheck;
    internal PhaseC3.Finish Terminal;
    internal string Endpoint => ledger.Route.Slug;
    private readonly CancellationTokenSource shutdown = new();

    internal async Task Close()
    {
        shutdown.Cancel();
        try { await Settled; }
        catch { throw new InvalidDataException(); }
        finally { shutdown.Dispose(); }
    }
    internal string Credential { get; } = fixture != null ? "fixture-only" : ledger.Route.IsOllama ? "unused" :
        Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? throw new InvalidOperationException();
    internal int PostLimit => ledger.Route.PostLimit;
    internal bool Diagnostic => ledger.Route.Diagnostic;
    internal PhaseC1? Transfer { get; } = ledger.Route.Handoff ? new(phase.Reference) : null;
    internal PhaseC2? Linked { get; } = ledger.Route.Linked ? new(phase.Reference) : null;
    internal PhaseC3? Detached { get; } = ledger.Route.Detached ? new(phase.Reference) : null;
    internal PhaseD? Files { get; } = ledger.Route.Files ? new(phase.Reference, ledger.Route.FileTask) : null;
    internal PhaseC1? Gates => Transfer ?? Linked?.Assignment ?? Detached?.Assignment;
    internal string ExpectedTool => Files != null ? Files.CurrentTool! : Detached != null ? "detach_task" : Linked != null ? PhaseC2.Name(Number) : Transfer == null ? Tool : PhaseC1.Name(Number);
    internal bool Lookup => Files != null ? Files.CurrentTool != null : Detached != null ? Number == 1 : Linked != null ? Number is >= 1 and <= 3 : Transfer != null ? Number is 1 or 2 : !ledger.Route.Pi && Number == PostLimit - 1;
    internal string? PreviousText;
    internal readonly StringBuilder PiText = new();
    internal int Number { get; private set; }
    internal long Finish;
    internal int Fragments;
    internal Task Settled { get; private set; } = Task.CompletedTask;
    private bool stopped;
    private int active;

    internal static JsonElement Parse(ReadOnlySpan<byte> bytes) =>
        JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });

    private void CatalogCheck(JsonElement root)
    {
        if (IsOllama)
        {
            Check(root.GetProperty("models").EnumerateArray().Count(m => m.GetProperty("name").ValueEquals(ModelId)) == 1);
            return;
        }
        var data = root.GetProperty("data");
        var route = ledger.Route;
        Check(data.GetProperty("id").ValueEquals(route.Model));
        var entry = data.GetProperty("endpoints").EnumerateArray().Single(e =>
            e.GetProperty("tag").ValueEquals(route.Slug) || e.GetProperty("provider_name").ValueEquals(route.Provider));
        Check(entry.GetProperty("tag").ValueEquals(route.Slug) && entry.GetProperty("provider_name").ValueEquals(route.Provider) &&
            entry.GetProperty("status").GetInt32() == 0 && entry.GetProperty("max_completion_tokens").GetInt32() >= 512);
        var supported = entry.GetProperty("supported_parameters").EnumerateArray().Select(p => p.GetString()).ToArray();
        Check(supported.Contains("tools") && supported.Contains("tool_choice") &&
            supported.Contains("max_tokens") && entry.GetProperty("context_length").GetInt32() == route.Context &&
            (route.Context * route.Prompt + 512 * route.Completion) / 1000000m <= route.Reserve);
        var pricing = entry.GetProperty("pricing");
        Check(pricing.TryGetProperty("prompt", out _) && pricing.TryGetProperty("completion", out _));
        foreach (var p in pricing.EnumerateObject())
        {
            // Discount metadata is numeric. Never apply it to a nonzero price.
            if (p.Name == "discount" && p.Value.GetRawText() == "0") continue;
            Check(p.Name is "prompt" or "completion" or "request" or "image" or "audio" or "web_search"
                or "internal_reasoning" or "input_cache_read" or "input_cache_write");
            var price = p.Value.GetString()!;
            decimal expected = p.Name switch
            {
                "prompt" or "input_cache_read" => route.Prompt,
                "completion" => route.Completion,
                _ => 0m
            };
            Check(price.Length is > 0 and <= 20 && price.All(c => char.IsAsciiDigit(c) || c == '.') &&
                decimal.Parse(price, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) * 1000000m == expected);
        }
    }

    internal byte[] Prepare(byte[] body)
    {
        Check(body.Length <= 32768);
        var root = Parse(body);
        foreach (var key in root.EnumerateObject())
            Check(key.Name is "model" or "messages" or "tools" or "stream" or "stream_options" || key.Name == "tool_choice" && !ledger.Route.Pi && (Files != null || (Detached != null ? Number is 1 or 3 : Gates != null ? Lookup : Number >= PostLimit - 1)) && key.Value.ValueEquals("auto"));
        Check(root.GetProperty("model").ValueEquals(ModelId) && root.GetProperty("stream").GetBoolean());
        var stream = root.GetProperty("stream_options").EnumerateObject().Single();
        Check(stream.Name == "include_usage" && stream.Value.GetBoolean());
        if (Files != null) Files.Validate(root, Number);
        else if (Detached != null) Detached.Validate(root, Number);
        else if (Linked != null) Linked.Validate(root, Number);
        else if (Transfer != null) Transfer.Validate(root, Number);
        else ValidateConversation(root);
        var json = JsonNode.Parse(body)!.AsObject();
        json.Add("max_completion_tokens", ledger.Route.MaxCompletion);
        if (IsOllama)
        {
            if (Files != null)
            {
                var compact = JsonSerializer.SerializeToUtf8Bytes(json, new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                Console.WriteLine($"D request={Number} bytes={compact.Length}");
                Files.CheckSize(compact.Length);
                Check(JsonNode.DeepEquals(json, JsonNode.Parse(compact)));
                return compact;
            }
            var payload = JsonSerializer.SerializeToUtf8Bytes(json);
            if (Detached != null) Console.WriteLine($"C3 request={Number} bytes={payload.Length}");
            if (Linked != null) Console.WriteLine($"C2 request={Number} bytes={payload.Length}");
            Check(payload.Length <= OllamaPhase.MaxBytes);
            return payload;
        }
        return RouterPayload(json);
    }

    private void ValidateConversation(JsonElement root)
    {
        var history = root.GetProperty("messages").EnumerateArray().ToArray();
        var agent = ledger.Route.Pi ? "terminal" : Number <= 2 ? "chat" : "directory";
        Check(history.Length > 1 && history[0].EnumerateObject().Count() == 2 &&
            history[0].GetProperty("role").ValueEquals("system") &&
            history[0].GetProperty("content").ValueEquals(SystemText(agent)));
        var messages = history[1..];
        bool continuation = !ledger.Route.Pi && Number == PostLimit;
        bool recall = Number == 2;
        Check(messages.Length == 1 + (recall ? 2 : 0) + (continuation ? 2 : 0));
        Check(messages[0].GetProperty("role").ValueEquals("user"));
        for (int index = 0; index < messages.Length; index++)
        {
            var message = messages[index];
            foreach (var field in message.EnumerateObject())
                Check(field.Name is "role" or "content" || continuation &&
                    (index == messages.Length - 2 && field.Name == "tool_calls" ||
                     index == messages.Length - 1 && field.Name == "tool_call_id"));
            if (message.TryGetProperty("content", out var content))
                Check(content.ValueKind is JsonValueKind.Null or JsonValueKind.String);
        }
        if (Number <= 1 || recall)
        {
            Check(messages[0].GetProperty("content").GetString()!.Contains(phase.Reference));
            if (recall)
                Check(messages[1].GetProperty("content").GetString()!.Contains(phase.Reference) &&
                    messages[1].GetProperty("role").ValueEquals("assistant") && messages[2].GetProperty("role").ValueEquals("user")
                    && !messages[2].GetProperty("content").GetString()!.Contains(phase.Reference));
        }
        if (ledger.Route.Pi)
        {
            Check(messages[0].GetProperty("content").ValueEquals(PhaseB.First(phase.Reference)));
            if (recall) Check(PreviousText != null && messages[1].GetProperty("content").ValueEquals(PreviousText) &&
                messages[2].GetProperty("content").ValueEquals(PhaseB.Second));
        }
        if (ledger.Route.Pi || Number < PostLimit - 1) Check(!root.TryGetProperty("tools", out _));
        else
        {
            var tool = root.GetProperty("tools").EnumerateArray().Single();
            var definition = tool.GetProperty("function");
            Check(tool.EnumerateObject().Count() == 2 && tool.GetProperty("type").ValueEquals("function") &&
                definition.GetProperty("name").ValueEquals(Tool) &&
                definition.EnumerateObject().All(field => field.Name is "name" or "description" or "parameters"));
            if (continuation)
            {
                var assistant = messages[messages.Length - 2];
                var result = messages[messages.Length - 1];
                var call = assistant.GetProperty("tool_calls").EnumerateArray().Single();
                var function = call.GetProperty("function");
                Check(phase.Code != null && call.GetProperty("type").ValueEquals("function") && assistant.GetProperty("role").ValueEquals("assistant") &&
                    call.GetProperty("id").GetString() == phase.CallId && function.GetProperty("name").ValueEquals(Tool) &&
                    result.GetProperty("role").ValueEquals("tool") && result.GetProperty("tool_call_id").GetString() == phase.CallId &&
                    result.GetProperty("content").GetString() == JsonSerializer.Serialize(phase.Code));
                Argument(Parse(Encoding.UTF8.GetBytes(function.GetProperty("arguments").GetString()!)));
            }
        }
    }

    private byte[] RouterPayload(JsonObject json)
    {
        string[] disabled = ["web", "file-parser", "response-healing", "context-compression"];
        json.Add("plugins", JsonSerializer.SerializeToNode(disabled.Select(id => new { id, enabled = false })));
        json.Add("provider", JsonSerializer.SerializeToNode(new
        {
            only = new[] { ledger.Route.Slug },
            max_price = new { prompt = ledger.Route.Prompt, completion = ledger.Route.Completion, request = 0 },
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

    private async Task<HttpResponseMessage> Send(bool post, byte[]? body, CancellationToken token, Uri? accountUrl = null)
    {
        var url = accountUrl ?? (post ? (IsOllama ? OllamaPhase.Completion : Completion) : ledger.Route.Catalog);
        if (IsOllama) Check(OllamaPhase.Allowed(url));
        if (fixture != null) url = new Uri(fixture.Address, url.PathAndQuery);
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.ConnectionClose = true;
        if (IsOllama && fixture == null)
        {
            Check(!HttpClient.DefaultProxy.IsBypassed(url) && HttpClient.DefaultProxy.GetProxy(url) == ledger.Route.Proxy);
            OllamaPhase.Authenticate(request);
        }
        else if (post || IsOllama) request.Headers.Authorization = new("Bearer", Credential);
        if (post)
        {
            request.Content = new ByteArrayContent(body!);
            request.Content.Headers.ContentType = new("application/json");
        }
        if (accountUrl == null) ledger.Reserve(post);
        else ledger.AccountRead();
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

    private (int Number, long Ms, int? Cached)? pending;

    internal void RecordResponse(long ms, int? cached)
    {
        Check(IsOllama && pending == null);
        pending = (Number, ms, cached);
    }

    internal async Task Reconcile(CancellationToken token)
    {
        Stage = "accounting";
        var receipt = pending!.Value;
        Check(receipt.Number == Number);
        var cost = await account.Correlate(ReadJson, Input, Output, receipt.Cached,
            fixture == null ? _ => Task.CompletedTask : fixture.Pause, token);
        token.ThrowIfCancellationRequested();
        ledger.Settle(Number, receipt.Ms, Input, Output, cost);
        pending = null;
    }

    // Serialize usage and balance together across baseline, lag checks and turns.
    private long? lastRead;
    internal static TimeSpan Remaining(TimeSpan elapsed) => TimeSpan.FromMilliseconds(6250) - elapsed;

    private async Task<JsonElement> ReadJson(Uri? accountUrl, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
        string operation = accountUrl == null ? "catalog" : accountUrl == OllamaPhase.Usage ? "usage" : "balance";
        int? status = null;
        string reason = "transport";
        try
        {
            if (accountUrl != null && fixture == null && lastRead is long previous)
            {
                var wait = Remaining(Stopwatch.GetElapsedTime(previous));
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeout.Token);
            }
            timeout.CancelAfter(fixture?.GetTimeout ?? TimeSpan.FromSeconds(10));
            using var catalog = await Send(false, null, timeout.Token, accountUrl);
            status = (int)catalog.StatusCode;
            if (catalog.StatusCode != HttpStatusCode.OK)
            {
                reason = status == 429 ? "rate-limit" : "http";
                throw new InvalidDataException();
            }
            if (((OwnedBody)catalog.Content).Media != "application/json")
            {
                reason = "non-json";
                throw new InvalidDataException();
            }
            using var stream = await catalog.Content.ReadAsStreamAsync(timeout.Token);
            using var data = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) != 0)
            {
                if (data.Length + read > (accountUrl == null ? 16 * 1024 * 1024 : 1024 * 1024))
                {
                    reason = "oversize";
                    throw new InvalidDataException();
                }
                data.Write(buffer, 0, read);
            }
            var result = Parse(data.ToArray());
            if (accountUrl != null) lastRead = Stopwatch.GetTimestamp();
            return result;
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested || shutdown.IsCancellationRequested) reason = "cancelled";
            else if (timeout.IsCancellationRequested) reason = "timeout";
            else if (error is JsonException) reason = "malformed-json";
            else if (error is InvalidDataException && reason == "transport") reason = "guard";
            Console.Error.WriteLine(FormattableString.Invariant($"GET operation={operation} status={status ?? 0} reason={reason}"));
            if (reason == "cancelled") throw;
            throw new InvalidDataException();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Check(Interlocked.Exchange(ref active, 1) == 0 && !stopped && pending == null && Settled.IsCompletedSuccessfully &&
            request.Method == HttpMethod.Post && request.RequestUri?.OriginalString ==
            (IsOllama ? "https://ollama.com:443/v1/chat/completions" : "https://openrouter.ai:443/api/v1/chat/completions") && ++Number <= PostLimit);
        stopped = true;
        StreamCheck = StreamGate.None;
        Terminal = PhaseC3.Finish.Missing;
        PiText.Clear();
        Stage = "outbound-validation";
        var body = Prepare(await request.Content!.ReadAsByteArrayAsync(token));
        if (Detached != null) await Detached.Before(Number, token);
        Stage = "catalog";
        CatalogCheck(await ReadJson(null, token));
        if (IsOllama && Number == 1)
        {
            await account.Baseline(ReadJson, PostLimit, token);
            if (fixture == null) Check(DateTimeOffset.UtcNow.Minute < (Files != null ? 40 : Linked != null || Detached != null ? 45 : 50));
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
            if (upstream.StatusCode == HttpStatusCode.OK) StreamCheck = StreamGate.Media;
            Check(upstream.StatusCode == HttpStatusCode.OK && ((OwnedBody)upstream.Content).Media == "text/event-stream");
            Stage = "response-validation";
            var reader = new PhaseStream(this, ledger, start);
            Settled = reader.Pump(upstream, deadline);
            if (Files != null || Gates != null || !ledger.Route.Pi && Number >= PostLimit - 1) await Settled;
            // A probe never delivers the buffered proposal to the SDK or runner.
            if (Diagnostic)
            {
                await Reconcile(token);
                Stage = "probe-validated";
                throw new InvalidDataException();
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(reader.Output) };
            response.Content.Headers.ContentType = new("text/event-stream");
            stopped = false;
            Volatile.Write(ref active, 0);
            return response;
        }
        catch { upstream?.Dispose(); deadline.Dispose(); throw; }
    }
}
