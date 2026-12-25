using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentFletch.ChatFixture;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

namespace AgentFletch.ChatFixtureTests;

internal interface ITraceClient
{
    List<JsonElement> Trace { get; }
    Task<JsonElement> Until(string type);
    Task<JsonElement> Command(string type, string id, string? message = null, bool success = true);
}

public partial class WebSocketTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Type(JsonElement item) => item.GetProperty("type").GetString()!;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private string Credential => "Bearer " + Convert.ToBase64String(_secret);

    private sealed class Viewer : IDisposable, ITraceClient
    {
        public ClientWebSocket Socket { get; } = new();
        public List<JsonElement> Trace { get; } = [];
        public void Dispose() => Socket.Dispose();

        public ValueTask Send(string text) =>
            Socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, Token);

        public async Task<JsonElement> Until(string type)
        {
            var buffer = new byte[8192];
            using var record = new MemoryStream();
            while (true)
            {
                var frame = await Socket.ReceiveAsync(buffer.AsMemory(), Token);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                record.Write(buffer, 0, frame.Count);
                if (!frame.EndOfMessage)
                    continue;
                var item = JsonElement.Parse(record.ToArray());
                Trace.Add(item);
                if (Type(item) == type)
                    return item;
                record.SetLength(0);
            }
        }

        public async Task<JsonElement> Command(string type, string id, string? message = null, bool success = true)
        {
            await Send(message == null ? JsonSerializer.Serialize(new { type, id }) :
                JsonSerializer.Serialize(new { type, id, message }));
            var response = await Until("response");
            Assert.Equal(type, response.GetProperty("command").GetString());
            Assert.Equal(id, response.GetProperty("id").GetString());
            Assert.Equal(success, response.GetProperty("success").GetBoolean());
            return response.TryGetProperty("data", out var data) ? data : default;
        }
    }

    private async Task<Viewer> Connect(Uri endpoint, string? origin = null)
    {
        var viewer = new Viewer();
        viewer.Socket.Options.SetRequestHeader("Authorization", Credential);
        if (origin != null)
            viewer.Socket.Options.SetRequestHeader("Origin", origin);
        await viewer.Socket.ConnectAsync(endpoint, Token);
        return viewer;
    }

    private sealed record Query(string City);

    private sealed class Lookup(bool block = false) : ITool<Query, string>
    {
        public string Name => "lookup";
        public string Description => "Look up a country.";
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (block)
            {
                using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
                await Release.Task;
            }
            return input.City == "Lima" ? "Peru" : "unknown";
        }
    }

    private static PiDispatcher Dispatcher(IQueuedAgentStore store, Microsoft.Extensions.AI.IChatClient model, Lookup tool) =>
        new(store, new AgentDefinition("fixture", "", model, [tool]), new("openai-completions", "fixture", ChatServer.Model));

    [Fact(Timeout = 30000)]
    public async Task SplitUnicodeParity()
    {
        await using var server = await ChatServer.StartAsync([], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = new SplitClient(Loopback.Adapt(http));
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, new()), id, _secret, Token);
        using var viewer = await Connect(host.Endpoint);
        await using var child = new StdioTests.Child(server, split: true);
        foreach (var client in new ITraceClient[] { viewer, child })
        {
            await client.Command("prompt", "p", "start");
            await client.Until("agent_settled");
            var updates = client.Trace.Where(x => Type(x) == "message_update").Select(x => x.GetProperty("assistantMessageEvent"));
            Assert.Equal("a😀b", string.Concat(updates.Where(x => Type(x) == "text_delta").Select(x => x.GetProperty("delta").GetString())));
            Assert.Equal("a😀b", updates.Single(x => Type(x) == "text_end").GetProperty("content").GetString());
            foreach (var invalid in new[] { "trailing", "malformed" })
            {
                await client.Command("prompt", invalid, invalid);
                await client.Until("agent_settled");
                var failed = client.Trace[^2].GetProperty("messages")[1];
                Assert.Equal("error", failed.GetProperty("stopReason").GetString());
                Assert.Equal("a", failed.GetProperty("content")[0].GetProperty("text").GetString());
                var history = await client.Command("get_messages", invalid + "-history");
                Assert.Single(history.GetProperty("messages").EnumerateArray(), x => x.GetProperty("role").GetString() == "assistant");
            }
            Assert.DoesNotContain(client.Trace, e => e.GetRawText().Contains("FFFD", StringComparison.OrdinalIgnoreCase));
        }
        await child.Finish();
        Assert.True(JsonNode.DeepEquals(Normalize(child.Trace), Normalize(viewer.Trace)));
    }

    [Theory(Timeout = 45000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectAtCommit(bool committed)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Pause(CancellationToken token)
            {
                entered.SetResult(token);
                return release.Task;
            }

            var gate = new ResponseGate();
            await using var server = await ChatServer.StartAsync([new(Reply.Tool, gate), new(Reply.Text)], TestContext.Current.CancellationToken);
            using var http = Loopback.Connect(server.Endpoint);
            using var model = Loopback.Adapt(http);
            var store = await SqliteAgentStore.OpenAsync(directory.FullName, Token);
            var id = (await store.CreateThreadAsync("fixture", Token)).Id;
            var wrapper = new GatedStore(store) { BeforeStart = committed ? null : Pause, AfterStart = committed ? Pause : null };
            var tool = new Lookup();
            await using var host = await LoopbackHost.StartAsync(Dispatcher(wrapper, model, tool), id, _secret, Token);
            using var viewer = await Connect(host.Endpoint);
            bool cancelled;
            try
            {
                await viewer.Send("""{"type":"prompt","message":"run"}""");
                var admission = await entered.Task.WaitAsync(Token);
                Assert.Equal(committed ? 1 : 0, (await store.ReadAsync(id, Token)).Runs.Length);
                await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
                cancelled = admission.IsCancellationRequested;
            }
            finally { release.TrySetResult(); }

            using var next = await Connect(host.Endpoint);
            var state = await next.Command("get_state", "s");
            gate.Release();
            Assert.Equal(committed, state.GetProperty("isStreaming").GetBoolean());
            if (committed)
                await next.Until("agent_settled");
            var messages = (await next.Command("get_messages", "m")).GetProperty("messages");
            Assert.Equal(committed ? 4 : 0, messages.GetArrayLength());
            Assert.Equal(committed ? 1 : 0, (await store.ReadAsync(id, Token)).Runs.Length);
            Assert.Equal(committed ? 1 : 0, tool.Calls);
            Assert.Equal(committed ? 2 : 0, server.Requests.Length);
            Assert.True(cancelled);
        }
        finally { directory.Delete(true); }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleIdleClear(bool durable)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            IQueuedAgentStore store = durable ? await SqliteAgentStore.OpenAsync(directory.FullName, Token) : new InMemoryAgentStore();
            var owner = durable ? await SqliteAgentStore.OpenAsync(directory.FullName, Token) : store;
            var wrapper = new GatedStore(store);
            var id = (await store.CreateThreadAsync("fixture", Token)).Id;
            await using var server = await ChatServer.StartAsync([], TestContext.Current.CancellationToken);
            using var http = Loopback.Connect(server.Endpoint);
            using var model = Loopback.Adapt(http);
            await using var host = await LoopbackHost.StartAsync(Dispatcher(wrapper, model, new()), id, _secret, Token);
            using var viewer = await Connect(host.Endpoint);
            await viewer.Command("get_state", "ready");
            var run = new Run(Guid.NewGuid(), id, "foreign", RunStatus.Created);
            wrapper.AfterRead = async () =>
            {
                await owner.StartRunAsync(run, 0, Token);
                await owner.EnqueueAsync(id, "fixture", QueuedInputKind.Steering, "retain", null, new(), Token);
            };
            await viewer.Command("clear_queue", "clear", success: false);
            var state = await owner.ReadAsync(id, Token);
            Assert.Equal("retain", Assert.Single(state.PendingInputs).Text);
            Assert.Equal(run.Id, state.Thread.ActiveRunId);
            await owner.CommitAsync(run with { Status = RunStatus.Cancelled }, state.Thread.Revision, [], Token);
        }
        finally { directory.Delete(true); }
    }

    [Fact(Timeout = 30000)]
    public async Task LocalAbortDoesNotRequireHistory()
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Tool, gate)], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var wrapper = new GatedStore(store);
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        var tool = new Lookup();
        await using var host = await LoopbackHost.StartAsync(Dispatcher(wrapper, model, tool), id, _secret, Token);
        using var viewer = await Connect(host.Endpoint);
        await viewer.Command("prompt", "p", "start");
        await gate.Entered.WaitAsync(Token);
        wrapper.AfterRead = () => throw new IOException();
        try
        {
            await viewer.Command("abort", "stop");
            await gate.Canceled.WaitAsync(Token);
            Assert.NotNull(wrapper.AfterRead);
            Assert.Equal(RunStatus.Cancelled, Assert.Single((await store.ReadAsync(id, Token)).Runs).Status);
            Assert.Equal(0, tool.Calls);
        }
        finally { gate.Release(); }
    }

    [Theory(Timeout = 30000)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ClaimPublication(bool producerFirst, bool clear)
    {
        var token = TestContext.Current.CancellationToken;
        var modelGate = new ResponseGate();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A text-only final is committed together with steering, before MessageEnded.
        // For a tool turn, hold the middleware exit until the reader sees turn_end.
        await using var server = await ChatServer.StartAsync(
            [new(producerFirst ? Reply.Text : Reply.Tool, modelGate), new(Reply.Text), new(Reply.Text), new(Reply.Text)], token);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var wrapper = new GatedStore(store)
        {
            AfterClaim = () =>
            {
                committed.TrySetResult();
                return resume.Task.WaitAsync(token);
            }
        };
        var agent = new AgentDefinition("fixture", "", model, [new Lookup()], middleware: new(tool: [(_, next, _) =>
        {
            next(after: (_, _) => new ValueTask(exit.Task.WaitAsync(token)));
            return default;
        }]));
        var dispatcher = new PiDispatcher(wrapper, agent, new("openai-completions", "fixture", ChatServer.Model));
        var id = (await store.CreateThreadAsync(agent.Id, token)).Id;
        await using var client = await dispatcher.AttachAsync(id, token);
        Task Send(string text) => client.DispatchAsync(Encoding.UTF8.GetBytes(text), token);
        await using var records = client.ReadAllAsync(token).GetAsyncEnumerator(token);
        List<JsonElement> trace = [];
        async Task ReadThrough(string type)
        {
            do
            {
                Assert.True(await records.MoveNextAsync());
                trace.Add(JsonElement.Parse(records.Current.Span));
            } while (Type(trace[^1]) != type);
        }

        await Send("""{"type":"prompt","message":"start"}""");
        await modelGate.Entered.WaitAsync(token);
        await Send("""{"type":"steer","message":"claimed"}""");
        await Send("""{"type":"follow_up","message":"pending"}""");
        await ReadThrough("queue_update");
        await ReadThrough("queue_update");
        modelGate.Release();
        if (!producerFirst)
        {
            await ReadThrough("turn_end");
            Assert.False(committed.Task.IsCompleted);
            exit.SetResult();
        }
        await committed.Task.WaitAsync(token);
        // Queue a mutation behind the store gate before the claim can be published.
        var mutation = Send(clear ? """{"type":"clear_queue"}""" : """{"type":"follow_up","message":"new"}""");
        Assert.False(mutation.IsCompleted);
        resume.SetResult();
        await mutation;
        await ReadThrough("agent_settled");
        var turn = trace.FindIndex(x => Type(x) == "turn_end");
        var updates = trace.Where(x => Type(x) == "queue_update").Skip(2).ToArray();
        Assert.True(turn >= 0 && trace.IndexOf(updates[0]) > turn);
        Assert.All(updates, x => Assert.Equal(0, x.GetProperty("steering").GetArrayLength()));
        Assert.Equal(clear ? "[]" : """["pending","new"]""", updates[0].GetProperty("followUp").GetRawText());
        Assert.Empty((await store.ReadAsync(id, token)).PendingInputs);
        Assert.Equal(clear ? 2 : 4, server.Requests.Length);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizeClearKeepsConcurrentArrival(bool durable)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            IQueuedAgentStore store = durable ? await SqliteAgentStore.OpenAsync(directory.FullName, token) : new InMemoryAgentStore();
            var owner = durable ? await SqliteAgentStore.OpenAsync(directory.FullName, token) : store;
            var wrapper = new GatedStore(store);
            var gate = new ResponseGate();
            await using var server = await ChatServer.StartAsync([new(Reply.Text, gate)], token);
            using var http = Loopback.Connect(server.Endpoint);
            using var model = Loopback.Adapt(http);
            var id = (await store.CreateThreadAsync("fixture", token)).Id;
            await using var host = await LoopbackHost.StartAsync(Dispatcher(wrapper, model, new()), id, _secret, token);
            using var viewer = await Connect(host.Endpoint);
            await viewer.Command("prompt", "p", "start");
            await gate.Entered.WaitAsync(token);
            await viewer.Command("steer", "a", "original");
            wrapper.AfterRead = async () =>
            {
                var limits = new RunLimits(maxInputChars: 1_400_000, maxInputBytes: 1_400_000, maxQueueBytes: 1_500_000);
                await owner.EnqueueAsync(id, "fixture", QueuedInputKind.FollowUp, new string('\u0001', 1_400_000), null, limits, token);
            };
            await viewer.Command("clear_queue", "race", success: false);
            await viewer.Command("clear_queue", "large", success: false);
            await viewer.Command("abort", "stop");
            var pending = (await owner.ReadAsync(id, token)).PendingInputs;
            Assert.Equal(2, pending.Length);
            Assert.Equal("original", pending[0].Text);
            Assert.Equal(1_400_000, pending[1].Text.Length);
            Assert.Single(viewer.Trace, x => Type(x) == "queue_update");
        }
        finally { directory.Delete(true); }
    }

    [Fact(Timeout = 30000)]
    public async Task TerminalFaultDuringLocalAbortClosesWithoutSettlement()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Tool, gate)], token);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var wrapper = new GatedStore(store) { RejectTerminal = true };
        var id = (await store.CreateThreadAsync("fixture", token)).Id;
        var tool = new Lookup();
        await using var client = await Dispatcher(wrapper, model, tool).AttachAsync(id, token);
        await client.DispatchAsync("""{"type":"prompt","message":"start"}"""u8.ToArray(), token);
        await gate.Entered.WaitAsync(token);
        try
        {
            await client.DispatchAsync("""{"type":"abort","id":"stop"}"""u8.ToArray(), token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        await client.Closed.WaitAsync(token);
        var trace = await client.ReadAllAsync(token).Select(bytes => JsonElement.Parse(bytes.Span)).ToListAsync(token);
        Assert.DoesNotContain(trace, x => Type(x) == "agent_settled");
        Assert.DoesNotContain(trace, x => x.TryGetProperty("id", out var value) && value.GetString() == "stop");
        Assert.NotNull((await store.ReadAsync(id, token)).Thread.ActiveRunId);
        Assert.Equal(0, tool.Calls);
    }

    private static JsonNode Normalize(List<JsonElement> trace)
    {
        var root = JsonSerializer.SerializeToNode(trace)!;
        Visit(root);
        return root;

        static void Visit(JsonNode? node)
        {
            if (node is JsonArray array)
                foreach (var child in array)
                    Visit(child);
            if (node is JsonObject obj)
            {
                if (obj["timestamp"] is { } time)
                {
                    Assert.True(time.GetValue<long>() > 0);
                    obj["timestamp"] = 0;
                }
                if (obj["sessionId"] is { } session)
                {
                    Assert.NotEqual(Guid.Empty, session.GetValue<Guid>());
                    obj["sessionId"] = Guid.Empty;
                }
                foreach (var property in obj)
                    Visit(property.Value);
            }
        }
    }

    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessParity(bool abort)
    {
        var first = new ResponseGate();
        var second = new ResponseGate();
        Step[] Steps(ResponseGate gate) => abort ? [new(Reply.Text, AfterFirstDelta: gate)] :
            [new(Reply.Tool, gate), new(Reply.Text), new(Reply.Text)];
        await using var server = await ChatServer.StartAsync([.. Steps(first), .. Steps(second)], TestContext.Current.CancellationToken);

        async Task Exercise(ITraceClient client, ResponseGate gate)
        {
            await client.Command("prompt", "p", "start");
            await gate.Entered.WaitAsync(Token);
            await client.Until("message_start");
            await client.Until("message_start");
            if (abort)
            {
                await client.Until("message_update");
                await client.Until("message_update");
            }
            await client.Command("steer", "a", "first");
            await client.Command("steer", "a", "duplicate", false);
            await client.Command("follow_up", "b", "last");
            Assert.Equal(2, (await client.Command("get_state", "s")).GetProperty("pendingMessageCount").GetInt32());
            if (abort)
                await client.Command("abort", "stop");
            else
            {
                gate.Release();
                await client.Until("agent_settled");
            }
            await client.Command("get_messages", "history");
            Assert.Equal(abort, Assert.Single(client.Trace, x => Type(x) == "agent_settled").GetProperty("aborted").GetBoolean());
            Assert.Equal(abort ? 1 : 2, client.Trace.Count(x => Type(x) == "agent_end"));
            if (!abort)
            {
                foreach (var type in new[] { "tool_execution_start", "tool_execution_end" })
                    Assert.Equal("call_fixture", Assert.Single(client.Trace, x => Type(x) == type).GetProperty("toolCallId").GetString());
                var turn = client.Trace.FindIndex(x => Type(x) == "turn_end");
                var removal = client.Trace.FindIndex(x => Type(x) == "queue_update" && x.GetProperty("steering").GetArrayLength() == 0);
                Assert.True(turn > 0 && removal > turn, $"turn_end {turn}, queue removal {removal}");
                var end = client.Trace.Last(x => Type(x) == "agent_end");
                Assert.Equal(5, end.GetProperty("messages")[1].GetProperty("usage").GetProperty("totalTokens").GetInt32());
            }
        }

        await using var child = new StdioTests.Child(server);
        await Exercise(child, first);
        await child.Finish();
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        var tool = new Lookup();
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, tool), id, _secret, Token);
        using var viewer = await Connect(host.Endpoint);
        await Exercise(viewer, second);
        Assert.Equal(abort ? 0 : 1, tool.Calls);
        Assert.Equal(abort ? 2 : 6, server.Requests.Length);
        Assert.DoesNotContain("fixture-only", JsonSerializer.Serialize(viewer.Trace));
        Assert.DoesNotContain(Convert.ToBase64String(_secret), JsonSerializer.Serialize(viewer.Trace));
        Assert.True(JsonNode.DeepEquals(Normalize(child.Trace), Normalize(viewer.Trace)));
    }

    [Fact(Timeout = 30000)]
    public async Task AuthorizationAndFraming()
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Text)], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        var other = (await store.CreateThreadAsync("fixture", Token)).Id;
        var dispatcher = Dispatcher(store, model, new());
        const string trusted = "https://local.example";
        await using var host = await LoopbackHost.StartAsync(dispatcher, id, _secret, Token, 128, [trusted]);
        Assert.Equal("127.0.0.1", host.Endpoint.Host);
        Assert.True(host.Endpoint.Port > 0);

        async Task Reject(Uri endpoint, string? auth, string? origin = null)
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            if (auth != null)
                socket.Options.SetRequestHeader("Authorization", auth);
            if (origin != null)
                socket.Options.SetRequestHeader("Origin", origin);
            await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(endpoint, Token));
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, socket.HttpStatusCode);
        }

        await Reject(host.Endpoint, null);
        await Reject(host.Endpoint, "Bearer wrong");
        await Reject(new Uri(host.Endpoint, "/sessions/" + other), Credential);
        await Reject(new Uri(host.Endpoint, "/sessions/"), Credential);
        await Reject(new Uri(host.Endpoint, "?token=ignored"), Credential);
        await Reject(host.Endpoint, Credential, trusted + ".invalid");
        await Reject(host.Endpoint, Credential, "null");
        await using var strict = await LoopbackHost.StartAsync(dispatcher, id, _secret, Token);
        await Reject(strict.Endpoint, Credential, trusted);

        async Task Invalid(byte[] payload, WebSocketMessageType kind, WebSocketCloseStatus expected)
        {
            using var bad = await Connect(host.Endpoint);
            var split = kind == WebSocketMessageType.Binary ? 0 : payload.Length - 1;
            if (split != 0)
                await bad.Socket.SendAsync(payload.AsMemory(0, split), kind, false, Token);
            await bad.Socket.SendAsync(payload.AsMemory(split), kind, true, Token);
            try
            {
                var frame = await bad.Socket.ReceiveAsync(new byte[256].AsMemory(), Token);
                Assert.Equal(WebSocketMessageType.Close, frame.MessageType);
                Assert.Equal(expected, bad.Socket.CloseStatus);
            }
            catch (WebSocketException ex) when (expected == WebSocketCloseStatus.InvalidPayloadData &&
                ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                // ManagedWebSocket rejects invalid text inside ReceiveAsync. The
                // underlying connection can reset before its 1007 reaches the peer.
                Assert.Equal(WebSocketState.Aborted, bad.Socket.State);
            }
        }

        const string prompt = """{"type":"prompt","message":"bad"}""";
        await Invalid(Encoding.UTF8.GetBytes(prompt.PadRight(129)), WebSocketMessageType.Text, WebSocketCloseStatus.MessageTooBig);
        await Invalid(Encoding.UTF8.GetBytes(prompt), WebSocketMessageType.Binary, WebSocketCloseStatus.InvalidMessageType);
        await Invalid([.. Encoding.UTF8.GetBytes(prompt), 0xf0, 0xff], WebSocketMessageType.Text, WebSocketCloseStatus.InvalidPayloadData);
        Assert.Empty((await store.ReadAsync(id, Token)).Runs);
        Assert.Empty(server.Requests);

        using var viewer = await Connect(host.Endpoint, trusted);
        await viewer.Command("new_session", "n", success: false);
        await viewer.Send("""{"type":"get_messages","threadId":"other","path":"/tmp"}""");
        Assert.False((await viewer.Until("response")).GetProperty("success").GetBoolean());
        await viewer.Send("{");
        Assert.Equal("parse", (await viewer.Until("response")).GetProperty("command").GetString());
        Assert.Equal(id, (await viewer.Command("get_state", "s")).GetProperty("sessionId").GetGuid());
        const string text = "😀\u2028a\u2029b";
        var bytes = Encoding.UTF8.GetBytes("{\"type\":\"prompt\",\"message\":\"" + text + "\"}");
        var size = bytes.Length;
        Array.Resize(ref bytes, 128);
        Array.Fill(bytes, (byte)' ', size, 128 - size);
        for (int i = 0; i < bytes.Length; i++)
            await viewer.Socket.SendAsync(bytes.AsMemory(i, 1), WebSocketMessageType.Text, false, Token);
        await viewer.Socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, Token);
        await viewer.Until("agent_settled");
        Assert.Equal(text, Assert.Single(server.Requests).GetProperty("messages")[0].GetProperty("content").GetString());
        await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact(Timeout = 45000)]
    public async Task StdioAndSocketRespectForeignSqliteLease()
    {
        var gate = new ResponseGate();
        var second = new ResponseGate();
        var race = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, gate), new(Reply.Text, second), new(Reply.Text, race)], TestContext.Current.CancellationToken);
        await using var child = new StdioTests.Child(server);
        var id = (await child.Command("get_state", "s")).GetProperty("sessionId").GetGuid();
        var store = await SqliteAgentStore.OpenAsync(child.DirectoryPath, Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, new()), id, _secret, Token);
        using var viewer = await Connect(host.Endpoint);
        await child.Command("prompt", "p", "one");
        await gate.Entered.WaitAsync(Token);
        await viewer.Command("prompt", "p", "two", false);
        await viewer.Command("abort", "no", success: false);
        gate.Release();
        await child.Until("agent_settled");
        await viewer.Command("prompt", "again", "three");
        await second.Entered.WaitAsync(Token);
        await child.Command("prompt", "again", "four", false);
        second.Release();
        await viewer.Until("agent_settled");
        const string prompt = """{"type":"prompt","message":"race"}""";
        await Task.WhenAll(viewer.Send(prompt).AsTask(), child.Send(prompt + "\n").AsTask());
        var pipeWon = (await child.Until("response")).GetProperty("success").GetBoolean();
        Assert.NotEqual(pipeWon, (await viewer.Until("response")).GetProperty("success").GetBoolean());
        await race.Entered.WaitAsync(Token);
        race.Release();
        await (pipeWon ? child.Until("agent_settled") : viewer.Until("agent_settled"));
        await child.Finish();
        Assert.Equal(3, server.Requests.Length);
        Assert.Equal(3, (await store.ReadAsync(id, Token)).Runs.Length);
    }

    [Theory(Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearThenArrivalThenAbort(bool claim)
    {
        var first = new ResponseGate();
        var second = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, first), new(Reply.Text, second)], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, new()), id, _secret, Token);
        using var a = await Connect(host.Endpoint);
        using var b = await Connect(host.Endpoint);
        await a.Command("prompt", "p", "start");
        await first.Entered.WaitAsync(Token);
        await b.Command("prompt", "p", "busy", false);
        await b.Command("steer", "s", "remove");
        Assert.Equal("remove", (await a.Command("clear_queue", "c")).GetProperty("steering")[0].GetString());
        await b.Command("follow_up", "f", "arrival");
        if (claim)
        {
            first.Release();
            await second.Entered.WaitAsync(Token);
        }
        await a.Command("abort", "stop");
        foreach (var client in new[] { a, b })
        {
            var state = await client.Command("get_state", "idle");
            Assert.False(state.GetProperty("isStreaming").GetBoolean());
            Assert.Equal(claim ? 0 : 1, state.GetProperty("pendingMessageCount").GetInt32());
            Assert.True(Assert.Single(client.Trace, x => Type(x) == "agent_settled").GetProperty("aborted").GetBoolean());
            Assert.Equal(claim ? 2 : 1, client.Trace.Count(x => Type(x) == "agent_end"));
            var updates = client.Trace.Where(x => Type(x) == "queue_update").Select(x =>
                x.GetProperty("steering").GetRawText() + x.GetProperty("followUp").GetRawText());
            var expected = new List<string> { "[\"remove\"][]", "[][]", "[][\"arrival\"]" };
            if (claim)
                expected.Add("[][]");
            Assert.Equal(expected, updates);
        }
        Assert.Equal(claim ? 2 : 1, server.Requests.Length);
        if (!claim)
        {
            await b.Command("prompt", "blocked", "skip", false);
            Assert.Equal("arrival", (await b.Command("clear_queue", "clear")).GetProperty("followUp")[0].GetString());
        }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectDuringModelAndTool(bool abort)
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Tool, gate), new(Reply.Text)], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        var tool = new Lookup(true);
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, tool), id, _secret, Token);
        using (var viewer = await Connect(host.Endpoint))
        {
            await viewer.Command("prompt", "p", "start");
            await gate.Entered.WaitAsync(Token);
            viewer.Socket.Abort();
        }
        using (var next = await Connect(host.Endpoint))
        {
            Assert.True((await next.Command("get_state", "p")).GetProperty("isStreaming").GetBoolean());
            Assert.Single(next.Trace);
            gate.Release();
            await next.Until("tool_execution_start");
            await next.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        }

        using var observer = await Connect(host.Endpoint);
        Assert.True((await observer.Command("get_state", "p")).GetProperty("isStreaming").GetBoolean());
        Assert.Single(observer.Trace);
        try
        {
            if (abort)
            {
                using var sender = await Connect(host.Endpoint);
                await sender.Send("""{"type":"abort","id":"stop"}""");
                await tool.Cancelled.Task.WaitAsync(Token);
                await observer.Command("prompt", "overlap", "no", false);
                Assert.DoesNotContain(observer.Trace, x => Type(x) == "agent_settled");
                Assert.NotNull((await store.ReadAsync(id, Token)).Thread.ActiveRunId);
                // Abort is awaiting the effect. A flood cannot accumulate behind it.
                for (int i = 0; i < 33; i++)
                    await sender.Send("""{"type":"get_state"}""");
                var close = await sender.Socket.ReceiveAsync(new byte[256].AsMemory(), Token);
                Assert.Equal(WebSocketMessageType.Close, close.MessageType);
                Assert.Equal(WebSocketCloseStatus.PolicyViolation, sender.Socket.CloseStatus);
            }
        }
        finally { tool.Release.TrySetResult(); }
        Assert.Equal(abort, (await observer.Until("agent_settled")).GetProperty("aborted").GetBoolean());
        await observer.Command("get_state", "done");
        Assert.Single(observer.Trace, x => Type(x) == "agent_end");
        Assert.Single(observer.Trace, x => Type(x) == "agent_settled");
        var result = Assert.Single(observer.Trace, x => Type(x) == "tool_execution_end");
        Assert.Equal(abort, result.GetProperty("isError").GetBoolean());
        Assert.Equal("call_fixture", result.GetProperty("toolCallId").GetString());
        using var final = await Connect(host.Endpoint);
        Assert.False((await final.Command("get_state", "p")).GetProperty("isStreaming").GetBoolean());
        var history = (await final.Command("get_messages", "h")).GetProperty("messages");
        Assert.Equal("call_fixture", history[2].GetProperty("toolCallId").GetString());
        if (abort)
            Assert.Contains("uncertain", history[2].GetRawText());
        Assert.Equal(2, final.Trace.Count);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(abort ? 1 : 2, server.Requests.Length);
    }

    [Fact(Timeout = 45000)]
    public async Task StandaloneDisconnectsStalledWriterOnly()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var assembly = Path.GetFullPath(Path.Combine(output.FullName, "../../../../..",
            "samples/AgentFletch.WebSockets/bin", output.Parent!.Name, output.Name, "AgentFletch.WebSockets.dll"));
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { assembly, directory.FullName },
            Environment = { ["ASPNETCORE_URLS"] = "http://0.0.0.0:0" }
        })!;
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(_secret, token);
            process.StandardInput.Close();
            var endpoint = new Uri((await process.StandardOutput.ReadLineAsync(token))!);
            Assert.Equal("127.0.0.1", endpoint.Host);
            using var slow = await Connect(endpoint);
            using var fast = await Connect(endpoint);
            await fast.Command("prompt", "p", new string('é', 60000));
            await fast.Until("agent_settled");
            // About 11 MiB, below both queue caps but larger than loopback TCP buffers.
            // Stop sending entirely so no subsequent input can trigger teardown.
            for (int i = 0; i < 16; i++)
                await slow.Send("""{"type":"get_messages"}""");
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            var buffer = new byte[65536];
            await Assert.ThrowsAsync<WebSocketException>(async () =>
            {
                int complete = 0;
                while (complete < 16)
                {
                    var frame = await slow.Socket.ReceiveAsync(buffer.AsMemory(), token);
                    if (frame.EndOfMessage)
                        complete++;
                }
            });
            Assert.Equal(2, (await fast.Command("get_state", "s")).GetProperty("messageCount").GetInt32());
            await fast.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None);
            directory.Delete(true);
        }
        Assert.Empty(await process.StandardOutput.ReadToEndAsync(token));
        Assert.Empty(await process.StandardError.ReadToEndAsync(token));
    }
}
