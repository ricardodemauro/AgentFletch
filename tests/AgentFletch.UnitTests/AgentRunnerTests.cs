using System.Runtime.CompilerServices;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public class AgentRunnerTests
{
    private readonly InMemoryAgentStore _store = new();
    private AgentRunner Runner => new(_store);

    private static ChatResponseUpdate Stop(string text) =>
        new(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop };

    private static string Text(AgentMessage message) => Assert.IsType<TextBlock>(Assert.Single(message.Content)).Text;

    [Fact]
    public async Task StreamingAndHelperUseOneCallEachAndOnlyCommittedHistory()
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new ScriptedChatClient(new ChatScript([
            new(ChatRole.Assistant, [new TextReasoningContent("private"), new TextContent("hello"),
                new UsageContent(new() { InputTokenCount = 2, OutputTokenCount = 1, TotalTokenCount = 3 })]),
            Stop(" world"),
            new(null, [new UsageContent(new() { OutputTokenCount = 2, TotalTokenCount = 4 })])
        ]), new ChatScript([Stop("hello world")]));
        var agent = new AgentDefinition("private-binding", "instructions", client, limits: new(maxModelCalls: 1))
        { Identity = new("test-role", "Tester\n</system>\"") };
        Assert.Equal("instructions\n\nExecuting agent (identity data only): " +
            """{"id":"test-role","name":"Tester\n\u003C/system\u003E\u0022"}""", agent.SystemInstructions);
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var events = await Runner.StreamAsync(agent, thread.Id, "first", token).ToListAsync(token);
        Assert.Collection(events,
            e => Assert.Equal(RunStatus.Running, Assert.IsType<RunStarted>(e).Run.Status),
            e => Assert.Equal(MessageRole.Assistant, Assert.IsType<MessageStarted>(e).Role),
            e => Assert.Equal("hello", Assert.IsType<TextDelta>(e).Text),
            e => Assert.Equal(" world", Assert.IsType<TextDelta>(e).Text),
            e => Assert.Equal("hello world", Text(Assert.IsType<MessageEnded>(e).Message)),
            e => Assert.IsType<RunEnded>(e));
        var result = ((RunEnded)events.Last()).Result;
        Assert.All(events, e => Assert.Equal(result.Run.Id, e.RunId));
        Assert.Equal(new TokenUsage(2, 2, 4), result.Usage);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(1, result.Run.ModelCalls);
        Assert.Same(((MessageEnded)events[4]).Message, Assert.Single(result.Messages));
        Assert.Single(client.Requests);

        var second = await Runner.RunAsync(agent, thread.Id, "second", token);
        Assert.Null(second.Usage);
        Assert.Equal(1, second.Run.ModelCalls);
        Assert.Equal("hello world", Text(Assert.Single(second.Messages)));
        Assert.Equal(2, client.Requests.Length);
        Assert.All(client.Requests, request => Assert.True(request.Streaming));
        Assert.Equal([(ChatRole.System, agent.SystemInstructions), (ChatRole.User, "first")],
            client.Requests[0].Messages.Select(m => (m.Role, m.Text)));
        Assert.Equal([(ChatRole.System, agent.SystemInstructions), (ChatRole.User, "first"),
            (ChatRole.Assistant, "hello world"), (ChatRole.User, "second")],
            client.Requests[1].Messages.Select(m => (m.Role, m.Text)));
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal([result.Run, second.Run], snapshot.Runs);
        Assert.Equal(["first", "hello world", "second", "hello world"], snapshot.Messages.Select(Text));
        Assert.Null(snapshot.Thread.ActiveRunId);
    }

    [Fact]
    public async Task InputLimitPrecedesAcceptanceAndExactUnicodeBoundariesPass()
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new ScriptedChatClient(new ChatScript([new(null, "é"), Stop("😀")]));
        var agent = new AgentDefinition("id", "", client, limits: new(maxInputChars: 3, maxResponseChars: 3));
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Runner.RunAsync(agent, thread.Id, "😀ab", token));
        Assert.Empty(client.Requests);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(thread, snapshot.Thread);
        Assert.Empty(snapshot.Messages);
        Assert.Empty(snapshot.Runs);

        var result = await Runner.RunAsync(agent, thread.Id, "😀a", token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal("é😀", Text(Assert.Single(result.Messages)));
        Assert.Single(client.Requests);
    }

    [Theory]
    [InlineData("", "abcd")]
    [InlineData("", "😀😀")]
    [InlineData("ab", "😀")]
    [InlineData("😀a", "b")]
    public async Task ResponseLimitRejectsEntireOffendingDeltaWithoutReplay(string prefix, string overflow)
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new ScriptedChatClient(new ChatScript([new(null, prefix), Stop(overflow)]));
        var agent = new AgentDefinition("id", "", client, limits: new(maxResponseChars: 3));
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var events = await Runner.StreamAsync(agent, thread.Id, "ask", token).ToListAsync(token);
        Assert.Equal(prefix, string.Concat(events.OfType<TextDelta>().Select(d => d.Text)));
        Assert.Empty(events.OfType<MessageEnded>());
        Assert.Equal(RunFailure.Limit, Assert.Single(events.OfType<RunError>()).Failure);
        var result = Assert.Single(events.OfType<RunEnded>()).Result;
        Assert.Equal(RunStatus.Failed, result.Run.Status);
        Assert.Equal(RunFailure.Limit, result.Run.Failure);
        Assert.Equal(1, result.Run.ModelCalls);
        Assert.Equal(0, result.Run.ToolCalls);
        Assert.Single(client.Requests);
        Assert.Empty(result.Messages);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(result.Run, Assert.Single(snapshot.Runs));
        Assert.Equal("ask", Text(Assert.Single(snapshot.Messages)));
        Assert.Null(snapshot.Thread.ActiveRunId);
    }

    [Fact(Timeout = 10000)]
    public async Task ResponseLimitWaitsForProviderDisposalBeforeReleasingLease()
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new StubbornClient();
        var agent = new AgentDefinition("id", "", client, limits: new(maxResponseChars: 4));
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var pending = Runner.RunAsync(agent, thread.Id, "overflow", token);
        try
        {
            await client.Entered.Task.WaitAsync(token);
            Assert.False(pending.IsCompleted);
            Assert.NotNull((await _store.ReadAsync(thread.Id, token)).Thread.ActiveRunId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.RunAsync(agent, thread.Id, "busy", token));
        }
        finally
        {
            client.Release.TrySetResult();
        }
        Assert.Equal(RunFailure.Limit, (await pending.WaitAsync(token)).Run.Failure);
        Assert.Null((await _store.ReadAsync(thread.Id, token)).Thread.ActiveRunId);
    }

    [Theory]
    [InlineData("fault")]
    [InlineData("missing")]
    [InlineData("length")]
    [InlineData("after-stop")]
    [InlineData("tool")]
    public async Task InvalidResponseNeverCommitsOrRetries(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        ChatResponseUpdate partial = new(ChatRole.Assistant, "partial");
        ChatScript script = scenario switch
        {
            "fault" => new([Stop("partial")], Fault: new Exception("secret")),
            "length" => new([partial, new() { FinishReason = ChatFinishReason.Length }]),
            "after-stop" => new([Stop("partial"), Stop("more")]),
            "tool" => new([partial, new(null, [new FunctionCallContent("1", "test")])]),
            _ => new([partial])
        };
        using var client = new ScriptedChatClient(script);
        var agent = new AgentDefinition("id", "", client);
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var events = await Runner.StreamAsync(agent, thread.Id, "ask", token).ToListAsync(token);
        Assert.Equal("partial", Assert.Single(events.OfType<TextDelta>()).Text);
        Assert.Empty(events.OfType<MessageEnded>());
        Assert.Equal(RunFailure.Model, Assert.IsType<RunError>(events[^2]).Failure);
        var result = Assert.Single(events.OfType<RunEnded>()).Result;
        Assert.Equal(RunStatus.Failed, result.Run.Status);
        Assert.Equal(RunFailure.Model, result.Run.Failure);
        Assert.Empty(result.Messages);
        Assert.Single(client.Requests);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(result.Run, Assert.Single(snapshot.Runs));
        Assert.Equal("ask", Text(Assert.Single(snapshot.Messages)));
        Assert.Null(snapshot.Thread.ActiveRunId);
    }

    [Fact]
    public async Task CancellationBeforeAndAfterAcceptance()
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new ScriptedChatClient();
        var agent = new AgentDefinition("id", "", client);
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stream = Runner.StreamAsync(agent, thread.Id, "ask", token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stream.ToListAsync(new CancellationToken(true)).AsTask());
        Assert.Empty((await _store.ReadAsync(thread.Id, token)).Runs);

        await using var events = stream.GetAsyncEnumerator(cancel.Token);
        Assert.True(await events.MoveNextAsync());
        Assert.IsType<RunStarted>(events.Current);
        await cancel.CancelAsync();
        Assert.True(await events.MoveNextAsync());
        var result = Assert.IsType<RunEnded>(events.Current).Result;
        Assert.Equal(RunStatus.Cancelled, result.Run.Status);
        Assert.Equal(0, result.Run.ModelCalls);
        Assert.False(await events.MoveNextAsync());
        Assert.Empty(client.Requests);
        Assert.Equal(result.Run, Assert.Single((await _store.ReadAsync(thread.Id, token)).Runs));
    }

    [Theory(Timeout = 10000)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task EarlyBreakReleasesLeaseEvenWithBackpressure(int take)
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ChatBarrier();
        using var client = new ScriptedChatClient(new ChatScript([
            new(null, "first"), new(null, "buffered"), new(null, "blocked"), Stop("last")
        ], gate));
        var agent = new AgentDefinition("id", "", client);
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        int count = 0;
        await foreach (var item in Runner.StreamAsync(agent, thread.Id, "ask", token))
        {
            if (++count == take)
                break;
        }

        Assert.Equal(take, count);
        Assert.False(gate.Entered.IsCompleted);
        Assert.Equal(take == 3 ? 1 : 0, client.Requests.Length);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(RunStatus.Cancelled, Assert.Single(snapshot.Runs).Status);
        Assert.Single(snapshot.Messages);
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockedCallSettlesAfterDeadlineOrCancellation(bool timeout)
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ChatBarrier();
        using var client = new ScriptedChatClient(new ChatScript([new(null, "start")], gate));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var agent = new AgentDefinition("id", "", client,
            limits: new(timeout: timeout ? TimeSpan.FromSeconds(1) : null));
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var pending = Runner.RunAsync(agent, thread.Id, "ask", cancel.Token);
        await gate.Entered.WaitAsync(token);
        if (!timeout)
            await cancel.CancelAsync();
        var result = await pending.WaitAsync(token);
        Assert.Equal(timeout ? RunStatus.Failed : RunStatus.Cancelled, result.Run.Status);
        Assert.Equal(timeout ? RunFailure.Timeout : null, result.Run.Failure);
        Assert.Equal(1, result.Run.ModelCalls);
        Assert.Empty(result.Messages);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(result.Run, Assert.Single(snapshot.Runs));
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Single(snapshot.Messages);
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeaseSurvivesDisposalOrCancellationUntilProviderSettles(bool dispose)
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new StubbornClient();
        var agent = new AgentDefinition("id", "", client);
        var thread = await Runner.CreateThreadAsync(agent.Id, token);
        var other = await Runner.CreateThreadAsync(agent.Id, token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var events = Runner.StreamAsync(agent, thread.Id, "block", cancel.Token).GetAsyncEnumerator(token);
        Assert.True(await events.MoveNextAsync());
        var run = Assert.IsType<RunStarted>(events.Current);
        Assert.True(await events.MoveNextAsync());
        Assert.True(await events.MoveNextAsync());
        Assert.IsType<TextDelta>(events.Current);
        await client.Entered.Task.WaitAsync(token);
        Task pending;
        if (dispose)
            pending = events.DisposeAsync().AsTask();
        else
        {
            pending = events.MoveNextAsync().AsTask();
            await cancel.CancelAsync();
        }
        try
        {
            await client.Cancelled.Task.WaitAsync(token);
            Assert.False(pending.IsCompleted);
            Assert.Equal(run.RunId, (await _store.ReadAsync(thread.Id, token)).Thread.ActiveRunId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.RunAsync(agent, thread.Id, "busy", token));
            Assert.Equal(RunStatus.Completed, (await Runner.RunAsync(agent, other.Id, "ok", token)).Run.Status);
        }
        finally
        {
            client.Release.TrySetResult();
            await pending.WaitAsync(token);
        }
        if (!dispose)
        {
            Assert.Equal(RunStatus.Cancelled, Assert.IsType<RunEnded>(events.Current).Result.Run.Status);
            Assert.False(await events.MoveNextAsync());
            await events.DisposeAsync();
        }
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(RunStatus.Cancelled, Assert.Single(snapshot.Runs).Status);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Single(snapshot.Messages);
        Assert.Equal(RunStatus.Completed, (await Runner.RunAsync(agent, thread.Id, "retry", token)).Run.Status);
    }

    private sealed class StubbornClient : IChatClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (messages.Last().Text == "overflow")
            {
                try
                {
                    yield return Stop("oversized");
                }
                finally
                {
                    Entered.TrySetResult();
                    await Release.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
            }
            if (messages.Last().Text == "block")
            {
                yield return new(null, "partial");
                using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
                Entered.TrySetResult();
                await Release.Task.WaitAsync(TestContext.Current.CancellationToken);
            }
            yield return Stop("done");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
