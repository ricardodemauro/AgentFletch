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
}
