using AgentFletch.ChatFixture;

namespace AgentFletch.ChatFixtureTests;

public class RunnerAdapterTests
{

    [Fact(Timeout = 15000)]
    public async Task StreamsGatedTextAndCommitsFinalThroughAdapter()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, gate)], token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var agent = new AgentDefinition("test", "Reply.", client);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        await using var events = runner.StreamAsync(agent, thread.Id, "hello", token).GetAsyncEnumerator(token);
        Assert.True(await events.MoveNextAsync());
        var start = Assert.IsType<RunStarted>(events.Current);
        Assert.True(await events.MoveNextAsync());
        Assert.IsType<MessageStarted>(events.Current);
        var first = events.MoveNextAsync().AsTask();
        await gate.Entered.WaitAsync(token);
        Assert.False(first.IsCompleted);
        Assert.Equal(start.RunId, (await store.ReadAsync(thread.Id, token)).Thread.ActiveRunId);
        gate.Release();
        Assert.True(await first);
        Assert.Equal("Hello", Assert.IsType<TextDelta>(events.Current).Text);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(" world", Assert.IsType<TextDelta>(events.Current).Text);
        Assert.True(await events.MoveNextAsync());
        var final = Assert.IsType<MessageEnded>(events.Current).Message;
        Assert.Equal("Hello world", Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text);
        Assert.Same(final, (await store.ReadAsync(thread.Id, token)).Messages.Last());
        Assert.True(await events.MoveNextAsync());
        var result = Assert.IsType<RunEnded>(events.Current).Result;
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(new TokenUsage(3, 2, 5), result.Usage);
        Assert.False(await events.MoveNextAsync());
        Assert.True(Assert.Single(server.Requests).GetProperty("stream").GetBoolean());
    }

    [Theory(Timeout = 15000)]
    [InlineData(Reply.Malformed)]
    [InlineData(Reply.Truncated)]
    public async Task CorruptStreamCannotCommitPartialOutput(Reply reply)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await ChatServer.StartAsync([new(reply)], token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var agent = new AgentDefinition("test", "", client);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var events = await runner.StreamAsync(agent, thread.Id, "hello", token).ToListAsync(token);
        Assert.Equal("partial", Assert.Single(events.OfType<TextDelta>()).Text);
        Assert.Empty(events.OfType<MessageEnded>());
        Assert.Equal(RunFailure.Model, Assert.Single(events.OfType<RunError>()).Failure);
        var result = Assert.Single(events.OfType<RunEnded>()).Result;
        Assert.Equal(RunStatus.Failed, result.Run.Status);
        Assert.Empty(result.Messages);
        var snapshot = await store.ReadAsync(thread.Id, token);
        Assert.Equal(result.Run, Assert.Single(snapshot.Runs));
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(MessageRole.User, Assert.Single(snapshot.Messages).Role);
        Assert.Single(server.Requests);
    }

    private sealed record Query(string City);

    private sealed class Lookup : ITool<Query, string>
    {
        public string Name => "lookup";
        public string Description => "Look up the country.";
        public List<ToolContext> Calls { get; } = [];

        public ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context);
            return ValueTask.FromResult(input.City == "Lima" ? "Peru" : "unexpected");
        }
    }

    [Fact(Timeout = 15000)]
    public async Task FragmentedToolRoundInvokesOnceAndReturnsOriginalIdOnWire()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await ChatServer.StartAsync([new(Reply.Tool), new(Reply.Text)], token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        var lookup = new Lookup();
        var runner = new AgentRunner(new InMemoryAgentStore());
        var agent = new AgentDefinition("test", "", client, [lookup]);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var result = await runner.RunAsync(agent, thread.Id, "city", token);

        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(2, result.Run.ModelCalls);
        Assert.Equal(1, result.Run.ToolCalls);
        Assert.Equal(new ToolContext(thread.Id, result.Run.Id, "call_fixture"), Assert.Single(lookup.Calls));
        Assert.Equal("Hello world", Assert.IsType<TextBlock>(Assert.Single(result.Messages[^1].Content)).Text);
        Assert.Equal(2, server.Requests.Length);
        Assert.All(server.Requests, request =>
        {
            Assert.True(request.GetProperty("stream").GetBoolean());
            Assert.Equal("lookup", request.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        });
        var history = server.Requests[1].GetProperty("messages");
        Assert.Equal(4, history.GetArrayLength());
        Assert.Equal(agent.SystemInstructions, history[0].GetProperty("content").GetString());
        var call = Assert.Single(history[2].GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("call_fixture", call.GetProperty("id").GetString());
        Assert.Equal("tool", history[3].GetProperty("role").GetString());
        Assert.Equal("call_fixture", history[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("\"Peru\"", history[3].GetProperty("content").GetString());
    }

    [Fact(Timeout = 15000)]
    public async Task RoutesToSeparateEndpointAndDeniesToolOnWire()
    {
        var token = TestContext.Current.CancellationToken;
        await using var unused = await ChatServer.StartAsync([new(Reply.Text)], token);
        await using var selected = await ChatServer.StartAsync([new(Reply.Tool), new(Reply.Text)], token);
        using var firstHttp = Loopback.Connect(unused.Endpoint);
        using var secondHttp = Loopback.Connect(selected.Endpoint);
        using var first = Loopback.Adapt(firstHttp);
        using var second = Loopback.Adapt(secondHttp);
        var lookup = new Lookup();
        var runner = new AgentRunner(new InMemoryAgentStore());
        var agent = new AgentDefinition("test", "", first, [lookup], middleware: new(
            model: [(_, next, _) => { next(second); return default; }],
            tool: [(_, _, _) => default]));
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var result = await runner.RunAsync(agent, thread.Id, "city", token);

        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Empty(unused.Requests);
        Assert.Equal(2, selected.Requests.Length);
        Assert.Empty(lookup.Calls);
        var reply = selected.Requests[1].GetProperty("messages")[3];
        Assert.Equal("call_fixture", reply.GetProperty("tool_call_id").GetString());
        Assert.Equal("Tool request rejected.", reply.GetProperty("content").GetString());
    }

    [Fact(Timeout = 15000)]
    public async Task InputGuardsKeepRejectedTurnsInAuditOnlyAcrossRoutes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var primary = await ChatServer.StartAsync([new(Reply.Text)], token);
        await using var alternate = await ChatServer.StartAsync([new(Reply.Text)], token);
        using var firstHttp = Loopback.Connect(primary.Endpoint);
        using var secondHttp = Loopback.Connect(alternate.Endpoint);
        using var first = Loopback.Adapt(firstHttp);
        using var second = Loopback.Adapt(secondHttp);
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var agent = new AgentDefinition("test", "", first, middleware: new(
            run: [(ctx, next, _) =>
            {
                if (ctx.Input != "run denied")
                    next();
                return default;
            }],
            model: [(ctx, next, _) =>
            {
                if (ctx.Run.Input != "model denied")
                    next(client: ctx.Run.Input == "alternate" ? second : first);
                return default;
            }]));
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        foreach (var input in new[] { "run denied", "model denied" })
        {
            var denied = await runner.RunAsync(agent, thread.Id, input, token);
            Assert.Equal(RunFailure.Rejected, denied.Run.Failure);
            Assert.Equal(0, denied.Run.ModelCalls);
        }
        Assert.Empty(primary.Requests);
        Assert.Empty(alternate.Requests);
        Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, thread.Id, "alternate", token)).Run.Status);
        Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, thread.Id, "primary", token)).Run.Status);

        var snapshot = await store.ReadAsync(thread.Id, token);
        Assert.Equal(["run denied", "model denied", "alternate", "primary"],
            snapshot.Messages.Where(m => m.Role == MessageRole.User)
                .Select(m => Assert.IsType<TextBlock>(Assert.Single(m.Content)).Text));
        Assert.Equal([agent.SystemInstructions, "alternate"], Assert.Single(alternate.Requests).GetProperty("messages")
            .EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Equal([agent.SystemInstructions, "alternate", "Hello world", "primary"], Assert.Single(primary.Requests).GetProperty("messages")
            .EnumerateArray().Select(m => m.GetProperty("content").GetString()));
    }

    [Fact(Timeout = 15000)]
    public async Task LatestSteeringRoutesExactBatchThroughAdapter()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ResponseGate();
        await using var primary = await ChatServer.StartAsync([new(Reply.Text, gate)], token);
        await using var alternate = await ChatServer.StartAsync([new(Reply.Text)], token);
        using var firstHttp = Loopback.Connect(primary.Endpoint);
        using var secondHttp = Loopback.Connect(alternate.Endpoint);
        using var first = Loopback.Adapt(firstHttp);
        using var second = Loopback.Adapt(secondHttp);
        var runner = new AgentRunner(new InMemoryAgentStore()) { Modes = new(QueueMode.All) };
        var agent = new AgentDefinition("id", "rules", first, middleware: new(model: [(ctx, next, _) =>
        {
            next(client: ctx.Run.Input == "alternate" ? second : first);
            return default;
        }]));
        var id = (await runner.CreateThreadAsync("id", token)).Id;
        var pending = runner.RunAsync(agent, id, "start", token);
        try
        {
            await gate.Entered.WaitAsync(token);
            foreach (var text in new[] { "one", "alternate" })
                await runner.EnqueueAsync(agent, id, QueuedInputKind.Steering, text, null, token);
        }
        finally { gate.Release(); }
        Assert.Equal(RunStatus.Completed, (await pending).Run.Status);
        Assert.Single(primary.Requests);
        Assert.Equal([agent.SystemInstructions, "start", "Hello world", "one", "alternate"],
            Assert.Single(alternate.Requests).GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("content").GetString()));
    }
}
