using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public class ScriptedChatClientTests
{
    [Fact]
    public async Task PlaysDistinctScriptsAndRecordsOrderedRequests()
    {
        var token = TestContext.Current.CancellationToken;
        using var fake = new ScriptedChatClient(
            new ChatScript([new(ChatRole.Assistant, "hel"), new(null, "lo")]),
            ChatScript.Full(new ChatResponse(new ChatMessage(ChatRole.Assistant, "second"))));
        IChatClient model = fake;
        var messages = new List<ChatMessage> { new(ChatRole.System, "rules"), new(ChatRole.User, "first") };
        var options = new ChatOptions { ModelId = "offline" };
        var chunks = await model.GetStreamingResponseAsync(messages, options, token)
            .Select(update => update.Text).ToArrayAsync(token);
        Assert.Equal(["hel", "lo"], chunks);
        messages[0].Contents.Clear();
        messages.Clear();
        options.ModelId = "changed";
        var reply = await model.GetResponseAsync([new(ChatRole.User, "next")], cancellationToken: token);
        Assert.Equal("second", Assert.Single(reply.Messages).Text);
        Assert.Collection(fake.Requests, first =>
        {
            Assert.True(first.Streaming);
            Assert.Equal("offline", first.Options?.ModelId);
            Assert.Equal([(ChatRole.System, "rules"), (ChatRole.User, "first")],
                first.Messages.Select(message => (message.Role, message.Text)));
        }, second =>
        {
            Assert.False(second.Streaming);
            Assert.Null(second.Options);
            var message = Assert.Single(second.Messages);
            Assert.Equal((ChatRole.User, "next"), (message.Role, message.Text));
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync([], cancellationToken: token));
    }

    [Fact]
    public async Task EmitsNativeToolRequestAndRecordsCorrelatedResult()
    {
        var token = TestContext.Current.CancellationToken;
        var call = new FunctionCallContent("lookup-1", "lookup", new Dictionary<string, object?> { ["id"] = 42 });
        using var fake = new ScriptedChatClient(
            new ChatScript([new(ChatRole.Assistant, [call])]),
            new ChatScript([new(ChatRole.Assistant, "done")]));
        var update = await fake.GetStreamingResponseAsync([], cancellationToken: token).SingleAsync(token);
        var actual = Assert.IsType<FunctionCallContent>(Assert.Single(update.Contents));
        Assert.Equal(("lookup-1", "lookup"), (actual.CallId, actual.Name));
        Assert.Equal(42, actual.Arguments!["id"]);
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(actual.CallId, "ok")]);
        await fake.GetResponseAsync([result], cancellationToken: token);
        var recorded = Assert.IsType<FunctionResultContent>(Assert.Single(Assert.Single(fake.Requests[1].Messages).Contents));
        Assert.Equal("lookup-1", recorded.CallId);
        Assert.Equal("ok", recorded.Result);
    }

    [Fact]
    public async Task FaultFollowsPartialOutputAndPropagatesOnBothPaths()
    {
        var token = TestContext.Current.CancellationToken;
        var fault = new IOException("scripted");
        using var model = new ScriptedChatClient(
            new ChatScript([new(ChatRole.Assistant, "partial")], Fault: fault),
            new ChatScript([], Fault: fault));
        await using var stream = model.GetStreamingResponseAsync([], cancellationToken: token).GetAsyncEnumerator(token);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal("partial", stream.Current.Text);
        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => stream.MoveNextAsync().AsTask()));
        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => model.GetResponseAsync([], cancellationToken: token)));
    }

    [Fact]
    public async Task BarrierAllowsIndependentSecondRequestBeforeRelease()
    {
        var token = TestContext.Current.CancellationToken;
        var barrier = new ChatBarrier();
        using var model = new ScriptedChatClient(
            new ChatScript([new(ChatRole.Assistant, "first")], barrier),
            new ChatScript([new(ChatRole.Assistant, "second")]));
        var pending = model.GetResponseAsync([], cancellationToken: token);
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(pending.IsCompleted);
        Assert.Equal("second", (await model.GetResponseAsync([], cancellationToken: token)).Text);
        barrier.Release();
        Assert.Equal("first", (await pending).Text);
    }

    [Fact]
    public async Task CancellationBeforeCallPreservesScriptAndDuringEnumerationUnblocksBarrier()
    {
        var barrier = new ChatBarrier();
        using var model = new ScriptedChatClient(new ChatScript([], barrier));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            model.GetResponseAsync([], cancellationToken: new CancellationToken(true)));
        Assert.Empty(model.Requests);
        var pending = model.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)
            .ToArrayAsync(source.Token).AsTask();
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(5), source.Token);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Single(model.Requests);
    }
}
