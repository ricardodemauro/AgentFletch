using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public class PiTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);
    private Task<SqliteAgentStore> OpenAsync() => SqliteAgentStore.OpenAsync(_folder.FullName, Token);
    private static readonly PiModel Model = new("openai-responses", "fixture", "script");
    private static ChatScript Answer(string text, ChatBarrier? gate = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }], gate);

    private sealed class Echo(ChatBarrier? gate = null, bool fail = false) : ITool<string, string>
    {
        public string Name => "echo";
        public string Description => "Test echo";
        public int Count { get; private set; }
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Count++;
            if (fail)
                throw new IOException("private fault");
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            if (gate != null)
                await gate.WaitAsync(CancellationToken.None);
            return input;
        }
    }

    private static ChatScript Call() => new([new ChatResponseUpdate(ChatRole.Assistant,
        [new TextContent("a"), new FunctionCallContent("full-id:7", "echo",
            new Dictionary<string, object?> { ["input"] = "x" }), new TextContent("b")])
    { FinishReason = ChatFinishReason.ToolCalls }]);

    private static async Task<PiConnection> Connect(IQueuedAgentStore store, AgentDefinition agent)
    {
        var thread = await store.CreateThreadAsync(agent.Id, Token);
        return await new PiDispatcher(store, agent, Model).AttachAsync(thread.Id, Token);
    }

    private static Task Send(PiConnection client, string command) =>
        client.DispatchAsync(Encoding.UTF8.GetBytes(command), Token);

    private static async Task<JsonNode> Read(PiConnection client)
    {
        var record = await client.ReadAllAsync(Token).FirstAsync(Token);
        return JsonNode.Parse(record.Span)!;
    }

    private static async Task<List<JsonNode>> Until(PiConnection client, string type = "agent_settled")
    {
        List<JsonNode> records = [];
        do { records.Add(await Read(client)); } while (records[^1]["type"]!.ToString() != type);
        return records;
    }

    private static void Match(JsonNode actual, string expected)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());
    }

    private static void Normalize(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj["timestamp"] is { } value)
            {
                Assert.True(value.GetValue<long>() > 0);
                obj["timestamp"] = 1;
            }
            foreach (var pair in obj)
                if (pair.Value != null)
                    Normalize(pair.Value);
        }
        if (node is JsonArray array)
            foreach (var item in array)
                Normalize(item!);
    }

    [Fact(Timeout = 30000)]
    public async Task SessionForwardsExactRevisionAuthorityAndOnlyCurrentInstructions()
    {
        var store = await OpenAsync();
        var row = await store.CreateAgentAsync("Note maker", "Summarize changes", "demo-v1", TestContext.Current.CancellationToken);
        var thread = await store.CreateThreadAsync(row.Binding, Token);
        using var model = new ScriptedChatClient(Answer("summary"));
        var registration = await AgentRevision.ResolveAsync(store, row.Binding, (_, _) => model, Token);
        var agent = new AgentRegistry([registration]).Get(row.Binding).Definition;
        const string prompt = """{"type":"prompt","message":"test"}""";
        await using var foreign = await new PiDispatcher(await OpenAsync(), agent, Model).AttachAsync(thread.Id, Token);
        await Send(foreign, prompt);
        Assert.False((await Read(foreign))["success"]!.GetValue<bool>());
        Assert.Empty(model.Requests);

        await using var client = await new PiDispatcher(store, agent, Model).AttachAsync(thread.Id, Token);
        await Send(client, prompt);
        Assert.True((await Read(client))["success"]!.GetValue<bool>());
        await Until(client);
        var request = Assert.Single(model.Requests);
        Assert.Equal(new AgentIdentity(row.Id.ToString("N"), row.Name).Compose(row.Instructions), request.Messages[0].Text);
        Assert.Empty(request.Options?.Tools ?? []);
        await store.ArchiveAgentAsync(row.Id, row.Binding, Token);
        await Send(client, prompt);
        Assert.False((await Read(client))["success"]!.GetValue<bool>());
        Assert.Single(model.Requests);
        Assert.Single((await store.ReadAsync(thread.Id, Token)).Runs);
    }

    [Theory(Timeout = 30000)]
    [InlineData("cap", RunStatus.Failed, RunFailure.Limit)]
    [InlineData("middleware", RunStatus.Failed, RunFailure.Tool)]
    [InlineData("interrupted", RunStatus.Interrupted, null)]
    [InlineData("abort", RunStatus.Cancelled, null)]
    public async Task CompletedToolTurnRemainsAuthoritative(string scenario, RunStatus status, RunFailure? failure)
    {
        var token = TestContext.Current.CancellationToken;
        using var model = new ScriptedChatClient(Call());
        var tool = new Echo(fail: scenario == "interrupted");
        var store = await OpenAsync();
        var middleware = new AgentMiddleware(tool: [(_, next, _) =>
        {
            next(after: (_, stop) => scenario switch
            {
                "middleware" => throw new InvalidOperationException("private fault"),
                "abort" => new ValueTask(Task.Delay(Timeout.Infinite, stop)),
                _ => default
            });
            return default;
        }]);
        await using var client = await Connect(store, new("id", "", model, [tool],
            limits: new(maxModelCalls: scenario == "cap" ? 1 : 2), middleware: middleware));
        await Send(client, """{"type":"prompt","message":"start"}""");
        var events = await Until(client, "turn_end").WaitAsync(token);
        if (scenario == "abort")
            await Send(client, """{"type":"abort"}""");
        events.AddRange(await Until(client));
        if (scenario == "abort")
            Match(await Read(client), """{"type":"response","command":"abort","success":true}""");
        Assert.Single(model.Requests);
        Assert.Equal(1, tool.Count);
        Assert.Single(events, e => e["type"]!.ToString() == "turn_start");
        var turn = Assert.Single(events, e => e["type"]!.ToString() == "turn_end");
        var ended = events.Where(e => e["type"]!.ToString() == "message_end").Select(e => e["message"]!).ToArray();
        Assert.Equal(3, ended.Length);
        Assert.Equal("toolUse", ended[1]["stopReason"]!.ToString());
        Assert.True(JsonNode.DeepEquals(ended[1], turn["message"]));
        Assert.Equal(scenario == "interrupted", ended[2]["isError"]!.GetValue<bool>());
        var summary = Assert.Single(events, e => e["type"]!.ToString() == "agent_end")["messages"]!.AsArray();
        Assert.Equal(ended.Length, summary.Count);
        for (int i = 0; i < ended.Length; i++)
            Assert.True(JsonNode.DeepEquals(ended[i], summary[i]));
        Assert.Equal(scenario == "abort", events[^1]["aborted"]!.GetValue<bool>());
        await Send(client, """{"type":"get_messages"}""");
        var history = (await Read(client))["data"]!["messages"]!.AsArray();
        Assert.Equal(3, history.Count);
        Assert.Equal("toolUse", history[1]!["stopReason"]!.ToString());
        Assert.True(JsonNode.DeepEquals(ended[2], history[2]));
        var snapshot = await store.ReadAsync(client.SessionId, token);
        var run = Assert.Single(snapshot.Runs);
        Assert.Equal(status, run.Status);
        Assert.Equal(failure, run.Failure);
        Assert.Equal(scenario == "interrupted" ? InvocationStatus.Uncertain : InvocationStatus.Succeeded,
            Assert.Single(snapshot.Invocations).Status);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnicodeBoundaries(bool durable)
    {
        IQueuedAgentStore store = durable ? await OpenAsync() : new InMemoryAgentStore();
        var tool = new Echo();
        var script = new ChatScript([
            new(ChatRole.Assistant, "\ud83d"),
            new(ChatRole.Assistant, "\ude00") { FinishReason = ChatFinishReason.Stop }
        ]);
        var brokenCall = new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("\ud83d"),
            new FunctionCallContent("bad", "echo", new Dictionary<string, object?> { ["input"] = "x" })])
            { FinishReason = ChatFinishReason.ToolCalls }]);
        (ChatScript Response, int Budget, RunFailure? Failure)[] cases =
        [
            (script, 2, null),
            (script, 1, RunFailure.Limit),
            (Answer("\ude00"), 2, RunFailure.Model),
            (Answer("\ud83d"), 2, RunFailure.Model),
            (brokenCall, 2, RunFailure.Model)
        ];
        foreach (var (response, budget, failure) in cases)
        {
            using var model = new ScriptedChatClient(response);
            await using var client = await Connect(store, new("id", "", model, [tool], limits: new(maxResponseChars: budget)));
            await Send(client, """{"type":"prompt","message":"start"}""");
            var events = await Until(client).WaitAsync(TestContext.Current.CancellationToken);
            var state = await store.ReadAsync(client.SessionId, Token);
            var run = Assert.Single(state.Runs);
            Assert.Equal(failure == null ? RunStatus.Completed : RunStatus.Failed, run.Status);
            Assert.Equal(failure, run.Failure);
            if (failure != null)
                Assert.Equal("error", events[^2]["messages"]![1]!["stopReason"]!.ToString());
            else
                Assert.Equal("😀", Assert.IsType<TextBlock>(state.Messages[^1].Content.Single()).Text);
            Assert.Equal(failure == null ? 2 : 1, state.Messages.Length);
            Assert.DoesNotContain(events, e => e.ToJsonString().Contains("FFFD", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(0, tool.Count);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task GoldenText()
    {
        using var model = new ScriptedChatClient(new ChatScript([
            new(ChatRole.Assistant, [new TextReasoningContent("private"), new TextContent("hé")])
                { RawRepresentation = "credential", ModelId = "private" },
            new(ChatRole.Assistant, [new TextContent("llo"), new UsageContent(new UsageDetails
                { InputTokenCount = 2, OutputTokenCount = 1, TotalTokenCount = 3 })]) { FinishReason = ChatFinishReason.Stop }
        ]));
        var store = await OpenAsync();
        using var unused = new ScriptedChatClient();
        var agent = new AgentDefinition("id", "private", unused, middleware: new(model: [
            (_, next, _) => { next(model); return default; }
        ]));
        await using var client = await Connect(store, agent);
        await Send(client, """{"id":"prompt-1","type":"prompt","message":"Hello","images":[]}""");
        var records = await Until(client).WaitAsync(TestContext.Current.CancellationToken);
        foreach (var record in records)
            Normalize(record);

        const string user = """{"role":"user","content":[{"type":"text","text":"Hello"}],"timestamp":1}""";
        const string zero = """{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"totalTokens":0,"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"total":0}}""";
        const string used = """{"input":2,"output":1,"cacheRead":0,"cacheWrite":0,"totalTokens":3,"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"total":0}}""";
        const string partial = """{"role":"assistant","timestamp":1,"api":"openai-responses","provider":"fixture","model":"script","usage":""" + zero + ""","content":[],"stopReason":"pending"}""";
        const string final = """{"role":"assistant","timestamp":1,"api":"openai-responses","provider":"fixture","model":"script","usage":""" + used + ""","content":[{"type":"text","text":"héllo"}],"stopReason":"stop"}""";
        string[] expected = [
            """{"id":"prompt-1","type":"response","command":"prompt","success":true,"data":{"disposition":"started"}}""",
            """{"type":"agent_start"}""",
            """{"type":"turn_start"}""",
            $$"""{"type":"message_start","message":{{user}}}""",
            $$"""{"type":"message_end","message":{{user}}}""",
            $$"""{"type":"message_start","message":{{partial}}}""",
            $$$"""{"type":"message_update","usage":{{{zero}}},"assistantMessageEvent":{"type":"text_start","contentIndex":0}}""",
            $$$"""{"type":"message_update","usage":{{{zero}}},"assistantMessageEvent":{"type":"text_delta","contentIndex":0,"delta":"hé"}}""",
            $$$"""{"type":"message_update","usage":{{{zero}}},"assistantMessageEvent":{"type":"text_delta","contentIndex":0,"delta":"llo"}}""",
            $$$"""{"type":"message_update","usage":{{{used}}},"assistantMessageEvent":{"type":"text_end","contentIndex":0,"content":"héllo"}}""",
            $$"""{"type":"message_end","message":{{final}}}""",
            $$"""{"type":"turn_end","message":{{final}},"toolResults":[]}""",
            $$"""{"type":"agent_end","willRetry":false,"messages":[{{user}},{{final}}]}""",
            """{"type":"agent_settled","aborted":false}"""
        ];
        Assert.Equal(expected.Length, records.Count);
        for (int i = 0; i < expected.Length; i++)
            Match(records[i], expected[i]);
        await Send(client, """{"type":"get_messages"}""");
        var history = await Read(client);
        Assert.DoesNotContain("private", history.ToJsonString());
        Assert.DoesNotContain("credential", history.ToJsonString());
        Assert.Empty(unused.Requests);
        Assert.Single(model.Requests);
        var messages = history["data"]!["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        Assert.Equal(Model.Api, messages[1]!["api"]!.ToString());
        Assert.Equal(Model.Provider, messages[1]!["provider"]!.ToString());
        Assert.Equal(Model.Model, messages[1]!["model"]!.ToString());
    }

    [Fact(Timeout = 30000)]
    public async Task MalformedAndUnsupportedNeverDispatch()
    {
        using var model = new ScriptedChatClient();
        await using var client = await Connect(new InMemoryAgentStore(), new("id", "", model));
        byte[][] invalid = [
            """{"id":"lost","type":"""u8.ToArray(), [0xff], new byte[524289],
            """{"type":"prompt","type":"abort"}"""u8.ToArray(),
            Encoding.UTF8.GetBytes(new string('[', 17) + new string(']', 17)),
            """{"type":"prompt","message":"\ud800"}"""u8.ToArray()
        ];
        foreach (var bytes in invalid)
        {
            await client.DispatchAsync(bytes, TestContext.Current.CancellationToken);
            Match(await Read(client), """{"type":"response","command":"parse","success":false,"error":"Failed to parse command."}""");
        }
        foreach (var json in new[]
        {
            """{"type":"prompt","message":"x","streamingBehavior":null}""",
            """{"type":"prompt","message":"x","images":[{"type":"image"}]}""",
            """{"type":"prompt","message":"/bash"}""",
            """{"type":"prompt","message":"x","threadId":"other"}""",
            """{"type":"set_steering_mode","mode":"ALL"}""",
            """{"type":"new_session","parentSession":"/private"}""",
            """{"type":"get_state","sessionId":"other"}""",
            """{"type":"prompt","message":"x","id":null}"""
        })
        {
            await Send(client, json);
            Assert.False((await Read(client))["success"]!.GetValue<bool>());
        }
        await Send(client, """{"id":"1","type":"set_model","modelId":"private"}""");
        Match(await Read(client), """{"id":"1","type":"response","command":"set_model","success":false,"error":"Unsupported command."}""");
        await Send(client, """{"id":"","type":"future"}""");
        Match(await Read(client), """{"id":"","type":"response","command":"future","success":false,"error":"Unsupported command."}""");
        Assert.Empty(model.Requests);
    }

    [Theory(Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolProjection(bool allowed)
    {
        using var model = new ScriptedChatClient(Call(), Answer("done"));
        var tool = new Echo();
        await using var client = await Connect(await OpenAsync(), new("id", "", model, [tool], allowTool: (_, _) => allowed));
        await Send(client, """{"type":"prompt","message":"go"}""");
        var records = await Until(client).WaitAsync(TestContext.Current.CancellationToken);
        var updates = records.Select(n => n["assistantMessageEvent"]).OfType<JsonNode>().ToArray();
        Match(updates[3], """{"type":"toolcall_start","contentIndex":1,"id":"full-id:7","toolName":"echo"}""");
        Match(updates[4], """{"type":"toolcall_delta","contentIndex":1,"delta":"{\"input\":\"x\"}"}""");
        Match(updates[5], """{"type":"toolcall_end","contentIndex":1,"toolCall":{"type":"toolCall","id":"full-id:7","name":"echo","arguments":{"input":"x"}}}""");
        Match(updates[7], """{"type":"text_delta","contentIndex":2,"delta":"b"}""");
        var executions = records.Where(n => n["type"]!.ToString().StartsWith("tool_execution", StringComparison.Ordinal)).ToArray();
        Assert.Equal(allowed ? 1 : 0, tool.Count);
        if (allowed)
        {
            Assert.Equal(2, executions.Length);
            Match(executions[0], """{"type":"tool_execution_start","toolName":"echo","toolCallId":"full-id:7","args":{"input":"x"}}""");
            Match(executions[1], """{"type":"tool_execution_end","toolName":"echo","toolCallId":"full-id:7","result":{"content":[{"type":"text","text":"\"x\""}],"details":"x"},"isError":false}""");
        }
        else
            Assert.Empty(executions);
        var turn = records.First(n => n["type"]!.ToString() == "turn_end");
        Assert.Equal("toolUse", turn["message"]!["stopReason"]!.ToString());
        var result = Assert.Single(turn["toolResults"]!.AsArray())!;
        Normalize(result);
        Match(result, allowed
            ? """{"role":"toolResult","timestamp":1,"toolName":"echo","toolCallId":"full-id:7","content":[{"type":"text","text":"\"x\""}],"details":"x","isError":false}"""
            : """{"role":"toolResult","timestamp":1,"toolName":"echo","toolCallId":"full-id:7","content":[{"type":"text","text":"Tool request rejected."}],"isError":true}""");
    }

    [Fact(Timeout = 30000)]
    public async Task SharedSessionAndQueueBoundaries()
    {
        var gate = new ChatBarrier();
        var next = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("first", gate), Answer("second"), Answer("third", next));
        var store = await OpenAsync();
        var host = new PiDispatcher(store, new("id", "", model), Model);
        var id = (await store.CreateThreadAsync("id", Token)).Id;
        var foreign = (await store.CreateThreadAsync("different", Token)).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.AttachAsync(foreign, Token));
        await using var a = await host.AttachAsync(id, Token);
        await using var b = await host.AttachAsync(id, Token);
        await Send(a, """{"type":"set_steering_mode","mode":"all"}""");
        Match(await Read(a), """{"type":"response","command":"set_steering_mode","success":true}""");
        await Send(b, """{"type":"set_follow_up_mode","mode":"all"}""");
        Match(await Read(b), """{"type":"response","command":"set_follow_up_mode","success":true}""");
        const string input = "😀\u2028é\u2029";
        var prompt = JsonSerializer.Serialize(new { type = "prompt", message = input, id = "p" });
        await Task.WhenAll(Send(a, prompt), Send(b, prompt));
        var first = (await Until(a, "response"))[^1];
        var fromB = await Until(b, "response");
        var second = fromB[^1];
        Assert.NotEqual(first["success"]!.GetValue<bool>(), second["success"]!.GetValue<bool>());
        var snapshot = await (await OpenAsync()).ReadAsync(id, Token);
        Assert.Equal(input, Assert.Single(snapshot.Runs).Input);
        Assert.NotNull(snapshot.Thread.ActiveRunId);
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        if (!fromB.Any(n => n["assistantMessageEvent"]?["type"]?.ToString() == "text_delta"))
            while ((await Read(b))["assistantMessageEvent"]?["type"]?.ToString() != "text_delta") { }
        await Send(a, """{"type":"prompt","id":"p","streamingBehavior":"steer","message":"duplicate"}""");
        Match((await Until(a, "response"))[^1], """{"id":"p","type":"response","command":"prompt","success":false,"error":"Duplicate ID or connection ID limit reached."}""");
        await Send(b, """{"type":"steer","message":"s","id":"q"}""");
        Match((await Until(b, "response"))[^1], """{"id":"q","type":"response","command":"steer","success":true,"data":{"disposition":"queued"}}""");
        Match(await Read(b), """{"type":"queue_update","steering":["s"],"followUp":[]}""");
        await Send(b, """{"type":"prompt","message":"s2","streamingBehavior":"steer"}""");
        Match(await Read(b), """{"type":"response","command":"prompt","success":true,"data":{"disposition":"queued"}}""");
        await Send(b, """{"type":"follow_up","message":"f"}""");
        Match((await Until(b, "response"))[^1], """{"type":"response","command":"follow_up","success":true,"data":{"disposition":"queued"}}""");
        await Send(b, """{"type":"prompt","message":"f2","streamingBehavior":"followUp"}""");
        await Until(b, "response");
        await Send(b, """{"type":"get_state"}""");
        Match((await Until(b, "response"))[^1], $$$"""{"type":"response","command":"get_state","success":true,"data":{"sessionId":"{{{id}}}","thinkingLevel":"off","isStreaming":true,"isCompacting":false,"autoCompactionEnabled":false,"steeringMode":"all","followUpMode":"all","messageCount":1,"pendingMessageCount":4}}""");
        Assert.Equal("q", (await (await OpenAsync()).ReadAsync(id, Token)).PendingInputs[0].CommandId);
        var otherHost = new PiDispatcher(await OpenAsync(), new("id", "", model), Model);
        await using var observer = await otherHost.AttachAsync(id, Token);
        await Send(observer, """{"type":"clear_queue"}""");
        Assert.False((await Read(observer))["success"]!.GetValue<bool>());
        gate.Release();
        await next.Entered.WaitAsync(Token);
        var before = await Until(b, "agent_end");
        Assert.False(before[^1]["willRetry"]!.GetValue<bool>());
        Assert.DoesNotContain(before, n => n["type"]!.ToString() == "agent_settled");
        Match(Assert.Single(before, n => n["type"]!.ToString() == "queue_update"),
            """{"type":"queue_update","steering":[],"followUp":["f","f2"]}""");
        next.Release();
        var after = await Until(b);
        Match(after[0], """{"type":"queue_update","steering":[],"followUp":[]}""");
        Assert.Single(after, n => n["type"]!.ToString() == "agent_end");
        Assert.Equal([new AgentIdentity("id", "id").Compose(""), input, "first", "s", "s2", "second", "f", "f2"], model.Requests[2].Messages.Select(m => m.Text));
        await Send(b, """{"type":"new_session"}""");
        Match(await Read(b), """{"type":"response","command":"new_session","success":true,"data":{"cancelled":false}}""");
        Assert.NotEqual(id, b.SessionId);
        Assert.Equal(id, a.SessionId);
        await Send(b, """{"type":"get_state"}""");
        var data = (await Read(b))["data"]!;
        Assert.Equal("one-at-a-time", data["steeringMode"]!.ToString());
        Assert.Equal("one-at-a-time", data["followUpMode"]!.ToString());
        Assert.Equal(0, data["messageCount"]!.GetValue<int>());
        Assert.Equal(8, (await store.ReadAsync(id, Token)).Messages.Length);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearThenArrivalThenAbort(bool claimed)
    {
        var first = new ChatBarrier();
        var second = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("first", first), Answer("second", second));
        var store = await OpenAsync();
        var host = new PiDispatcher(store, new("id", "", model), Model);
        var id = (await store.CreateThreadAsync("id", Token)).Id;
        await using var a = await host.AttachAsync(id, Token);
        await using var b = await host.AttachAsync(id, Token);
        await Send(a, """{"type":"prompt","message":"begin"}""");
        await first.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var started = await Until(a, "message_update");
        Assert.True(started[0]["success"]!.GetValue<bool>());
        Assert.Equal("text_delta", (await Read(a))["assistantMessageEvent"]!["type"]!.ToString());
        await Send(a, """{"type":"steer","message":"discard"}""");
        await Send(a, """{"type":"follow_up","message":"also discard"}""");
        await Send(a, """{"type":"clear_queue","id":"clear"}""");
        var cleared = await Until(a, "queue_update");
        Assert.True(cleared[0]["success"]!.GetValue<bool>());
        await Until(a, "queue_update");
        Match(await Read(a), """{"type":"response","id":"clear","command":"clear_queue","success":true,"data":{"steering":["discard"],"followUp":["also discard"]}}""");
        Match(await Read(a), """{"type":"queue_update","steering":[],"followUp":[]}""");
        await Send(b, """{"type":"follow_up","message":"intervening"}""");
        Match(await Read(a), """{"type":"queue_update","steering":[],"followUp":["intervening"]}""");
        if (claimed)
        {
            first.Release();
            await second.Entered.WaitAsync(Token);
        }
        await Send(a, """{"type":"abort"}""");
        var trace = await Until(a, "response");
        Assert.False(trace[^3]["willRetry"]!.GetValue<bool>());
        Match(trace[^2], """{"type":"agent_settled","aborted":true}""");
        Match(trace[^1], """{"type":"response","command":"abort","success":true}""");
        var snapshot = await (await OpenAsync()).ReadAsync(id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(claimed ? 2 : 1, snapshot.Runs.Length);
        Assert.Equal(RunStatus.Cancelled, snapshot.Runs[^1].Status);
        await Send(a, """{"type":"get_state"}""");
        var data = (await Read(a))["data"]!;
        Assert.False(data["isStreaming"]!.GetValue<bool>());
        Assert.Equal(claimed ? 0 : 1, data["pendingMessageCount"]!.GetValue<int>());
        if (!claimed)
        {
            Assert.Equal("intervening", Assert.Single(snapshot.PendingInputs).Text);
            await Send(a, """{"type":"prompt","message":"bypass"}""");
            Assert.False((await Read(a))["success"]!.GetValue<bool>());
            await Send(a, """{"type":"clear_queue"}""");
            Match(await Read(a), """{"type":"response","command":"clear_queue","success":true,"data":{"steering":[],"followUp":["intervening"]}}""");
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ExplicitDrainRequiresExactQueueAndSharesOneEpisodeAcrossConnections()
    {
        var gate = new ChatBarrier();
        var initial = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("cancel", initial), Answer("a", gate), Answer("b"));
        var store = await OpenAsync();
        var agent = new AgentDefinition("id", "", model);
        var id = (await store.CreateThreadAsync(agent.Id, Token)).Id;
        var host = new PiDispatcher(store, agent, Model);
        await using var observer = await host.AttachAsync(id, Token);
        await Send(observer, """{"type":"prompt","message":"start"}""");
        await initial.Entered.WaitAsync(TestContext.Current.CancellationToken);
        await Send(observer, """{"type":"follow_up","message":"later"}""");
        await Send(observer, """{"type":"steer","message":"first"}""");
        await Send(observer, """{"type":"abort"}""");
        await Until(observer);
        Assert.True((await Read(observer))["success"]!.GetValue<bool>());
        var current = await store.ReadAsync(id, Token);
        Assert.False(await host.TryDrainAsync(id, new(current.Thread, current.PendingInputs.RemoveAt(0)), Token));

        var condition = new QueueCondition(current.Thread, current.PendingInputs);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var accepted = await Task.WhenAll(host.TryDrainAsync(id, condition, request.Token),
            host.TryDrainAsync(id, condition, request.Token));
        Assert.Single(accepted, value => value);
        await request.CancelAsync();
        await gate.Entered.WaitAsync(Token);
        var first = await Until(observer, "message_update");
        Match(first[0], """{"type":"queue_update","steering":[],"followUp":["later"]}""");
        Assert.Single(first, e => e["type"]!.ToString() == "message_end");
        gate.Release();
        var rest = await Until(observer);
        Assert.Single(rest, e => e["type"]!.ToString() == "queue_update");
        Assert.Single(rest, e => e["type"]!.ToString() == "message_end" && e["message"]!["role"]!.ToString() == "user");
        Match(rest[^1], """{"type":"agent_settled","aborted":false}""");
        await Send(observer, """{"type":"get_state"}""");
        Assert.Equal("response", (await Read(observer))["type"]!.ToString());
        var saved = await (await OpenAsync()).ReadAsync(id, Token);
        Assert.Equal(["start", "first", "later"], saved.Runs.Select(run => run.Input));
        Assert.Equal(RunStatus.Cancelled, saved.Runs[0].Status);
        Assert.All(saved.Runs.Skip(1), run => Assert.Equal(RunStatus.Completed, run.Status));
        Assert.Empty(saved.PendingInputs);
        Assert.False(await host.TryDrainAsync(id, condition, Token));
    }

    [Fact(Timeout = 30000)]
    public async Task CancellationRetainsLeaseAndDoesNotReplay()
    {
        var gate = new ChatBarrier();
        var tool = new Echo(gate);
        using var model = new ScriptedChatClient(Call(), Answer("next"));
        var store = await OpenAsync();
        var host = new PiDispatcher(store, new("id", "", model, [tool]), Model);
        var id = (await store.CreateThreadAsync("id", Token)).Id;
        await using var a = await host.AttachAsync(id, Token);
        await using var b = await host.AttachAsync(id, Token);
        await Send(a, """{"type":"prompt","message":"start"}""");
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var abort = Send(a, """{"type":"abort"}""");
        try
        {
            await tool.Cancelled.Task.WaitAsync(Token);
            await Send(b, """{"type":"prompt","message":"overlap"}""");
            Assert.False((await Until(b, "response"))[^1]["success"]!.GetValue<bool>());
            Assert.NotNull((await store.ReadAsync(id, Token)).Thread.ActiveRunId);
            Assert.False(abort.IsCompleted);
        }
        finally { gate.Release(); }
        await abort;
        await Until(a);
        var state = await store.ReadAsync(id, Token);
        Assert.Null(state.Thread.ActiveRunId);
        Assert.Equal(InvocationStatus.Uncertain, Assert.Single(state.Invocations).Status);
        await Send(a, """{"type":"prompt","message":"next"}""");
        await Until(a);
        Assert.Equal(1, tool.Count);
    }

    [Fact(Timeout = 30000)]
    public async Task ByteLimitSignalsDisconnectBeforeRecordCountLimit()
    {
        using var model = new ScriptedChatClient(Answer(new string('x', 200000)));
        await using var client = await Connect(new InMemoryAgentStore(), new("id", "", model));
        await Send(client, """{"type":"prompt","message":"once"}""");
        await Until(client).WaitAsync(TestContext.Current.CancellationToken);
        for (int i = 0; i < 256 && !client.Closed.IsCompleted; i++)
            await Send(client, """{"type":"get_messages"}""");
        Assert.True(client.Closed.IsCompleted);
        var records = await client.ReadAllAsync(Token).ToListAsync(Token);
        Assert.InRange(records.Count, 1, 255);
        Assert.Equal(16 * 1024 * 1024 / records[0].Length, records.Count);
        Assert.Single(model.Requests);
    }

    [Fact(Timeout = 30000)]
    public async Task SlowReaderDisconnectsWithoutRepeatingWork()
    {
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(new ChatScript([
            .. Enumerable.Range(0, 300).Select(_ => new ChatResponseUpdate(ChatRole.Assistant, "x")),
            new ChatResponseUpdate(ChatRole.Assistant, "y") { FinishReason = ChatFinishReason.Stop }], gate));
        var store = new InMemoryAgentStore();
        var host = new PiDispatcher(store, new("id", "", model), Model);
        var id = (await store.CreateThreadAsync("id", Token)).Id;
        await using var slow = await host.AttachAsync(id, Token);
        await Send(slow, """{"type":"prompt","message":"once"}""");
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(256, await slow.ReadAllAsync(Token).CountAsync(Token));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Send(slow, """{"type":"abort"}"""));
        await using var resumed = await host.AttachAsync(id, Token);
        gate.Release();
        var events = await Until(resumed);
        Assert.DoesNotContain(events, n => n["type"]!.ToString() == "agent_start");
        Assert.Single(model.Requests);
        Assert.Equal(RunStatus.Completed, Assert.Single((await store.ReadAsync(id, Token)).Runs).Status);
    }

    [Fact(Timeout = 30000)]
    public async Task FailureAfterAcceptanceIsNotAnotherResponse()
    {
        using var model = new ScriptedChatClient(new ChatScript([new(ChatRole.Assistant, "partial")],
            Fault: new InvalidOperationException("secret credential")));
        await using var client = await Connect(new InMemoryAgentStore(), new("id", "", model));
        await Send(client, """{"type":"prompt","message":"go","id":"p"}""");
        var trace = await Until(client).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Single(trace, n => n["type"]!.ToString() == "response");
        Assert.DoesNotContain(trace, n => n.ToJsonString().Contains("secret"));
        Assert.Equal("error", trace[^4]["message"]!["stopReason"]!.ToString());
        Match(trace[^1], """{"type":"agent_settled","aborted":false}""");
        await Send(client, """{"type":"prompt","message":"go","id":"p"}""");
        Assert.False((await Read(client))["success"]!.GetValue<bool>());
        Assert.Single(model.Requests);
    }

    [Fact(Timeout = 30000)]
    public async Task OversizeEventClosesOutputButRunnerFinishesOnce()
    {
        var gate = new ChatBarrier();
        var store = new InMemoryAgentStore();
        using var model = new ScriptedChatClient(Answer(new string('\u0001', 1_400_000), gate));
        var host = new PiDispatcher(store, new("id", "", model, limits: new(maxResponseChars: 1_400_000)), Model);
        var id = (await store.CreateThreadAsync("id", Token)).Id;
        await using var client = await host.AttachAsync(id, Token);
        await Send(client, """{"type":"prompt","id":"a","message":"once"}""");
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var initial = await client.ReadAllAsync(Token).ToListAsync(Token);
        Match(JsonNode.Parse(initial[0].Span)!, """{"type":"response","command":"prompt","success":true,"id":"a","data":{"disposition":"started"}}""");
        Assert.NotNull((await store.ReadAsync(id, Token)).Thread.ActiveRunId);
        gate.Release();
        while ((await store.ReadAsync(id, Token)).Thread.ActiveRunId != null)
            await Task.Delay(10, Token);
        Assert.Equal(RunStatus.Completed, Assert.Single((await store.ReadAsync(id, Token)).Runs).Status);
        Assert.Single(model.Requests);
    }

    [Fact(Timeout = 30000)]
    public async Task QueueCapStopsWithDurableRecoveryAndIdleClear()
    {
        var first = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("reply", first), Answer("next"));
        var store = await OpenAsync();
        await using var client = await Connect(store, new("id", "", model, limits: new(maxQueuedRuns: 1)));
        await Send(client, """{"type":"prompt","message":"start"}""");
        await first.Entered.WaitAsync(TestContext.Current.CancellationToken);
        await Send(client, """{"type":"follow_up","message":"one"}""");
        await Send(client, """{"type":"follow_up","message":"two"}""");
        first.Release();
        var events = await Until(client);
        Assert.Equal(2, events.Count(n => n["type"]!.ToString() == "agent_end"));
        var state = await (await OpenAsync()).ReadAsync(client.SessionId, Token);
        Assert.Equal("two", Assert.Single(state.PendingInputs).Text);
        await Send(client, """{"type":"new_session"}""");
        Assert.False((await Read(client))["success"]!.GetValue<bool>());
        await Send(client, """{"type":"clear_queue"}""");
        Match(await Read(client), """{"type":"response","command":"clear_queue","success":true,"data":{"steering":[],"followUp":["two"]}}""");
        Assert.Equal(2, model.Requests.Length);
    }
}
