using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static PhaseA;

internal sealed class PhaseFixture
{
    private PhaseFixture() { }
    private CancellationTokenSource stop = null!;
    internal Uri Address { get; private set; } = null!;
    private PhaseA phase = null!;
    private int gets, posts;
    private string fault = "";
    private const string Provider = "Fixture";
    private const string Slug = "fixture/test";

    internal static async Task Verify()
    {
        var fixture = new PhaseFixture();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(fixture.Handle);
        await app.StartAsync();
        fixture.Address = new(app.Urls.Single());
        foreach (var fault in new[] { "", "price", "redirect", "identity", "cost", "usage", "duplicate", "argument", "disconnect", "cancel" })
            await fixture.Case(fault);
        await Replay();
        Console.WriteLine("Phase A offline checks passed");
    }

    private async Task Case(string mode)
    {
        using var cancellation = new CancellationTokenSource();
        stop = cancellation;
        phase = new();
        fault = mode;
        gets = posts = 0;
        var path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(path, JsonSerializer.Serialize(new PhaseApproval(Build, Model, Slug, Provider,
                Address, DateTimeOffset.UtcNow.AddMinutes(5), true, true, true, true)));
            using (var ledger = new PhaseLedger(path))
            using (var wire = new PhaseWire(phase, ledger, this))
            {
                bool passed = false;
                try { await phase.Run(wire, stop.Token); passed = true; }
                catch (InvalidDataException) when (fault != "") { }
                catch (OperationCanceledException) when (fault == "cancel") { }
                Check(passed == (fault == ""));
                var expected = fault switch
                {
                    "" => (4, 4, 1),
                    "price" => (1, 0, 0),
                    "argument" or "duplicate" => (3, 3, 0),
                    _ => (1, 1, 0)
                };
                Check((gets, posts, phase.Calls) == expected);
                if (passed)
                {
                    Check(wire.Settled.IsCompletedSuccessfully);
                    var mismatch = new
                    {
                        model = Model,
                        stream = true,
                        stream_options = new { include_usage = true },
                        tools = new[] { new { type = "function", function = new { name = Tool } } },
                        messages = new object[]
                        {
                            new { role = "user", content = "lookup" },
                            new { role = "assistant", tool_calls = new[] { new { type = "function", id = phase.CallId, function = new { name = Tool, arguments = "{\"id\":7}" } } } },
                            new { role = "tool", tool_call_id = phase.CallId, content = "wrong" }
                        }
                    };
                    try { wire.Prepare(JsonSerializer.SerializeToUtf8Bytes(mismatch)); throw new Exception("Mismatched result"); }
                    catch (InvalidDataException) { }
                    try { ledger.Reserve(false); throw new Exception("Attempt overflow"); }
                    catch (InvalidDataException) { }
                }
            }
            try { using var reuse = new PhaseLedger(path); throw new Exception("Reused ledger"); }
            catch (JsonException) { }
        }
        finally { File.Delete(path); }
    }

    private async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        if (request.Method == "GET")
        {
            Check(request.Path == PhaseWire.Catalog.AbsolutePath && !request.Headers.ContainsKey("Authorization") && ++gets == posts + 1);
            await response.WriteAsJsonAsync(new
            {
                data = new[] { new { id = Model, supported_parameters = new[] { "tools", "tool_choice" }, context_length = 65536,
                    pricing = new { prompt = fault == "price" ? "0.0001" : "0", completion = "0" } } }
            }, token);
            return;
        }
        Check(request.Method == "POST" && request.Path == PhaseWire.Completion.AbsolutePath &&
            request.Headers.Authorization == "Bearer fixture-only" && ++posts == gets);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: token);
        var route = body.GetProperty("provider");
        Check(body.GetProperty("max_completion_tokens").GetInt32() == 512 && !body.TryGetProperty("max_tokens", out _) &&
            route.GetProperty("only").EnumerateArray().Single().ValueEquals(Slug) &&
            !route.GetProperty("allow_fallbacks").GetBoolean() && route.GetProperty("require_parameters").GetBoolean() &&
            new[] { "prompt", "completion", "request" }.All(k => route.GetProperty("max_price").GetProperty(k).GetInt32() == 0));
        if (fault == "redirect") { response.Redirect("/retry"); return; }
        response.ContentType = "text/event-stream";
        async Task Frame(object? delta, string? finish = null)
        {
            object[] choices = delta == null ? [] : [new { index = 0, delta, finish_reason = finish }];
            var chunk = new
            {
                id = "chatcmpl-test",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = Model,
                provider = fault == "identity" ? "unexpected" : Provider,
                choices,
                usage = delta != null || fault == "usage" ? null :
                    new { prompt_tokens = 4, completion_tokens = 2, total_tokens = 6, cost = fault == "cost" ? 1 : 0, is_byok = false }
            };
            await response.WriteAsync($"data: {JsonSerializer.Serialize(chunk)}\n\n", token);
            await response.Body.FlushAsync(token);
        }
        await Frame(new { role = "assistant" });
        if (fault == "disconnect") { context.Abort(); return; }
        if (posts == 3)
        {
            var first = new { index = 0, id = "call_a", type = "function", function = new { name = Tool, arguments = "{\"id\":" } };
            await Frame(new { tool_calls = new[] { first } });
            if (fault == "duplicate") await Frame(new { tool_calls = new[] { first } });
            await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = fault == "argument" ? "8}" : "7}" } } } });
        }
        else
        {
            await Frame(new { content = "The shipment is ready. " });
            if (posts == 1)
            {
                await phase.FirstDelta.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                if (fault == "cancel")
                {
                    stop.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                }
            }
            await Frame(new { content = posts == 4 ? phase.Code : phase.Reference });
        }
        await Frame(new { }, posts == 3 ? "tool_calls" : "stop");
        await Frame(null);
        await response.WriteAsync("data: [DONE]\n\n", token);
    }

    // Exercise the real transport below the SDK when a peer drops the
    // connection before reading, after a partial body and after receipt.
    private static async Task Replay()
    {
        foreach (int bytes in new[] { 0, 512, 4096 })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = new Uri($"http://{listener.LocalEndpoint}/");
            using var transport = PhaseWire.Transport(endpoint, true);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(new byte[4096]) };
            var task = transport.SendAsync(request, deadline.Token);
            using (var peer = await listener.AcceptTcpClientAsync(deadline.Token))
            {
                await peer.GetStream().ReadExactlyAsync(new byte[bytes], deadline.Token);
                peer.Client.LingerState = new(true, 0);
            }
            try { using var response = await task; throw new Exception("Unexpected success"); }
            catch (HttpRequestException) { }
            Check(!listener.Pending());
            // A second send on the stale invoker must fail before another dial.
            using var repeat = new HttpRequestMessage(HttpMethod.Get, endpoint);
            try { using var response = await transport.SendAsync(repeat, deadline.Token); throw new Exception("Reconnected"); }
            catch (HttpRequestException) { }
            Check(!listener.Pending());
        }
    }
}
