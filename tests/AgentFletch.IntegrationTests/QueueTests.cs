using System.Text;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public class QueueTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);
    private Task<SqliteAgentStore> OpenAsync() => SqliteAgentStore.OpenAsync(_folder.FullName, Token);

    private async Task<(IQueuedAgentStore Owner, IQueuedAgentStore Other)> StoresAsync(bool durable)
    {
        if (durable)
            return (await OpenAsync(), await OpenAsync());
        var memory = new InMemoryAgentStore();
        return (memory, memory);
    }

    private static ChatScript Answer(string text, ChatBarrier? gate = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }], gate);

    private static ChatScript Calls(params string[] ids) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [.. ids.Select(id =>
            new FunctionCallContent(id, "echo", new Dictionary<string, object?> { ["input"] = id }))])
        { FinishReason = ChatFinishReason.ToolCalls }]);

    private sealed class Echo(ChatBarrier? gate = null) : ITool<string, string>
    {
        public string Name => "echo";
        public string Description => "Echo input.";
        public List<string> Inputs { get; } = [];
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Inputs.Add(input);
            if (gate != null)
                await gate.WaitAsync(CancellationToken.None);
            return input;
        }
    }

    private static string[] Transcript(ChatRequest request) =>
        [.. request.Messages.Select(m => m.Contents.Single() switch
        {
            FunctionCallContent call => "call " + call.CallId,
            FunctionResultContent result => "result " + result.CallId,
            TextContent text => text.Text,
            _ => throw new InvalidOperationException()
        })];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueConditionRejectsReplacedLeaseAndConcurrentArrivals(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var thread = await owner.CreateThreadAsync("id", Token);
        var first = new Run(Guid.NewGuid(), thread.Id, "one", RunStatus.Created);
        var lease = await owner.StartRunAsync(first, thread.Revision, Token);
        var stale = new QueueCondition(lease, []);
        var idle = await owner.CommitAsync(first with { Status = RunStatus.Cancelled }, lease.Revision, [], Token);
        var second = new Run(Guid.NewGuid(), thread.Id, "two", RunStatus.Created);
        var current = await other.StartRunAsync(second, idle.Revision, Token);

        async Task Reject(QueueCondition condition)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ClearQueueAsync(thread.Id, condition, Token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.EnqueueAsync(thread.Id, "id", QueuedInputKind.Steering, "stale", null, new(), condition, Token).AsTask());
        }

        await Reject(stale);
        var arrival = await owner.EnqueueAsync(thread.Id, "id", QueuedInputKind.Steering, "retain", null, new(), Token);
        await Reject(new(current, []));
        var state = await other.ReadAsync(thread.Id, Token);
        Assert.Equal(current, state.Thread);
        Assert.Equal(arrival, Assert.Single(state.PendingInputs));
        await other.CommitAsync(second with { Status = RunStatus.Cancelled }, current.Revision, [], Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.ClearQueueAsync(thread.Id, new(idle, [arrival]), Token).AsTask());
        Assert.Equal(arrival, Assert.Single(await owner.ClearQueueAsync(thread.Id, Token)));
    }

    [Fact]
    public async Task ExactBytesOrNoDispatchAndNoDeniedHistory()
    {
        using var model = new ScriptedChatClient(Answer("reply"), Answer("ok"));
        var store = await OpenAsync();
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var agent = new AgentDefinition("id", "é", model, limits: new(maxContextBytes: 4 + Encoding.UTF8.GetByteCount(new AgentIdentity("id", "id").Compose("é"))));
        var overflow = await runner.RunAsync(agent, id, "😀x", Token);
        Assert.Equal(RunFailure.ContextLimit, overflow.Run.Failure);
        Assert.Empty(model.Requests);
        await runner.RunAsync(agent, id, "😀", Token);
        Assert.Equal([agent.SystemInstructions, "😀"], Transcript(Assert.Single(model.Requests)));
        var denied = new AgentDefinition("id", "rules", model, middleware: new(run: [(_, _, _) => default]));
        Assert.Equal(RunFailure.Rejected, (await runner.RunAsync(denied, id, "excluded", Token)).Run.Failure);
        await runner.RunAsync(new("id", "rules", model), id, "new", Token);
        Assert.Equal([denied.SystemInstructions, "😀", "reply", "new"], Transcript(model.Requests[1]));
        Assert.Equal(6, (await (await OpenAsync()).ReadAsync(id, Token)).Messages.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task WholeHistoricalToolRunFitsOrIsDropped(int adjustment)
    {
        using var model = new ScriptedChatClient(Answer("old"), Calls("a"), Answer("done"), Answer("ok"));
        var runner = new AgentRunner(await OpenAsync());
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var agent = new AgentDefinition("id", "s", model, [new Echo()]);
        await runner.RunAsync(agent, id, "past", Token);
        await runner.RunAsync(agent, id, "ask", Token);
        var tool = agent.ToolRegistry["echo"].Declaration;
        int exact = Encoding.UTF8.GetByteCount(tool.Name + tool.Description + tool.JsonSchema.GetRawText() +
            agent.SystemInstructions + "ask" + "a" + "echo" + "{\"input\":\"a\"}" + "a" + "\"a\"" + "done" + "new");
        var latest = new AgentDefinition("id", "s", model, agent.Tools, limits: new(maxContextBytes: exact + adjustment));
        await new AgentRunner(await OpenAsync()).RunAsync(latest, id, "new", Token);
        Assert.Equal(adjustment == 0 ? [agent.SystemInstructions, "ask", "call a", "result a", "done", "new"] :
            new[] { agent.SystemInstructions, "new" }, Transcript(model.Requests[3]));
        var snapshot = await (await OpenAsync()).ReadAsync(id, Token);
        Assert.Equal(8, snapshot.Messages.Length);
        Assert.Equal(InvocationStatus.Succeeded, Assert.Single(snapshot.Invocations).Status);
    }

    [Fact]
    public async Task MandatoryToolBatchCannotBeEvicted()
    {
        using var model = new ScriptedChatClient(Calls("a"));
        var store = await OpenAsync();
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var agent = new AgentDefinition("id", "", model, [new Echo()]);
        var tool = agent.ToolRegistry["echo"].Declaration;
        var bytes = Encoding.UTF8.GetByteCount(tool.Name + tool.Description + tool.JsonSchema.GetRawText() + agent.SystemInstructions + "ask");
        var result = await runner.RunAsync(new("id", "", model, agent.Tools, new(maxContextBytes: bytes)), id, "ask", Token);
        Assert.Equal(RunFailure.ContextLimit, result.Run.Failure);
        Assert.Single(model.Requests);
        Assert.Equal(3, (await store.ReadAsync(id, Token)).Messages.Length);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false, QueueMode.OneAtATime)]
    [InlineData(true, QueueMode.OneAtATime)]
    [InlineData(false, QueueMode.All)]
    [InlineData(true, QueueMode.All)]
    public async Task BatchBoundaryThenFinalSteeringThenSerialFollowUps(bool durable, QueueMode mode)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner) { Modes = new(mode, mode) };
        var writer = new AgentRunner(other);
        var gate = new ChatBarrier();
        var tool = new Echo(gate);
        using var model = new ScriptedChatClient(Calls("a", "b"), Answer("one"), Answer("two"),
            Answer("three"), Answer("four"));
        var agent = new AgentDefinition("id", "rules", model, [tool]);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var execution = runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token).AsTask();
        try
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            long revision = (await other.ReadAsync(id, Token)).Thread.Revision;
            foreach (var text in new[] { "f1", "s1", "s2", "f2" })
                await writer.EnqueueAsync(agent, id, text[0] == 's' ? QueuedInputKind.Steering :
                    QueuedInputKind.FollowUp, text, text, Token);
            var active = await other.ReadAsync(id, Token);
            Assert.Equal(revision, active.Thread.Revision);
            Assert.Equal([0L, 1, 2, 3], active.PendingInputs.Select(i => i.Position));
            Assert.Equal(["a"], tool.Inputs);
            Assert.Single(model.Requests);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                writer.DrainAsync(agent, id, Token).ToListAsync(Token).AsTask());
            using var independent = new ScriptedChatClient(Answer("ok"));
            var second = (await writer.CreateThreadAsync("id", Token)).Id;
            Assert.Equal(RunStatus.Completed, (await writer.RunAsync(new("id", "", independent), second, "go", Token)).Run.Status);
        }
        finally { gate.Release(); }
        var events = await execution.WaitAsync(Token);
        Assert.Equal(["a", "b"], tool.Inputs);
        Assert.Equal(mode == QueueMode.All ? 2 : 3, events.OfType<RunEnded>().Count());
        Assert.All(events.OfType<RunEnded>(), e => Assert.Equal(RunStatus.Completed, e.Result.Run.Status));
        Assert.Equal(mode == QueueMode.All ? 2 : 4, events.OfType<QueueChanged>().Count());
        var expected = new List<string> { agent.SystemInstructions, "ask" };
        var batches = mode == QueueMode.All ? new[] { "s1 s2", "f1 f2" } : ["s1", "s2", "f1", "f2"];
        Assert.Equal(batches.Length + 1, model.Requests.Length);
        for (int i = 0; i <= batches.Length; i++)
        {
            var actual = model.Requests[i].Messages;
            Assert.Equal(expected, actual.Select(m => m.Role == ChatRole.Tool ?
                "result " + Assert.IsType<FunctionResultContent>(m.Contents.Single()).CallId :
                m.Contents.Count == 2 ? string.Join(",", m.Contents.Cast<FunctionCallContent>().Select(c => c.CallId)) : m.Text));
            if (i == batches.Length)
                break;
            if (i == 0)
                expected.AddRange(["a,b", "result a", "result b"]);
            else
                expected.Add(new[] { "one", "two", "three" }[i - 1]);
            expected.AddRange(batches[i].Split(' '));
        }
        var after = await other.ReadAsync(id, Token);
        Assert.Empty(after.PendingInputs);
        Assert.Null(after.Thread.ActiveRunId);
        Assert.Equal(["ask", "s1", "s2", "f1", "f2"], after.Messages.Where(m => m.Role == MessageRole.User)
            .Select(m => ((TextBlock)m.Content.Single()).Text));
    }

    [Theory(Timeout = 30000)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DeniedMemberOfSteeringBatchNeverLeaksAcrossRuns(bool durable, bool modelGuard)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner) { Modes = new(QueueMode.All) };
        var gate = new ChatBarrier();
        var echo = new Echo(gate);
        using var model = new ScriptedChatClient(Calls("x"), Answer("ok"));
        var agent = new AgentDefinition("id", "s", model, [echo], middleware: new(
            run: [(ctx, next, _) =>
            {
                if (modelGuard || ctx.Input != "deny")
                    next();
                return default;
            }],
            model: [(ctx, next, _) =>
            {
                if (!modelGuard || ctx.Run.Input != "deny")
                    next();
                return default;
            }]));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var pending = runner.RunAsync(agent, id, "ask", Token);
        try
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            foreach (var text in new[] { "deny", "last" })
                await new AgentRunner(other).EnqueueAsync(agent, id, QueuedInputKind.Steering, text, null, Token);
        }
        finally { gate.Release(); }
        Assert.Equal(RunFailure.Rejected, (await pending).Run.Failure);
        Assert.Single(model.Requests);
        Assert.Equal(5, (await other.ReadAsync(id, Token)).Messages.Length);
        await runner.RunAsync(agent, id, "safe", Token);
        Assert.Equal([agent.SystemInstructions, "ask", "call x", "result x", "safe"], Transcript(model.Requests[1]));
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearThenNewClaimThenCancelPreservesLaterPendingWork(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner);
        var writer = new AgentRunner(other);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var gate = new ChatBarrier();
        var guard = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("first", gate), Answer("resumed"));
        var agent = new AgentDefinition("id", "", model, middleware: new(run: [async (ctx, next, token) =>
        {
            if (ctx.Input == "claimed")
                await guard.WaitAsync(token);
            next();
        }]));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var execution = runner.RunAsync(agent, id, "ask", stop.Token);
        await gate.Entered.WaitAsync(Token);
        var old = await writer.EnqueueAsync(agent, id, QueuedInputKind.Steering, "old", null, Token);
        Assert.Equal(old, Assert.Single(await writer.ClearQueueAsync(id, Token)));
        var claimed = await writer.EnqueueAsync(agent, id, QueuedInputKind.Steering, "claimed", null, Token);
        Assert.True(claimed.Position > old.Position);
        gate.Release();
        await guard.Entered.WaitAsync(Token);
        Assert.Empty(await writer.ClearQueueAsync(id, Token));
        var later = await writer.EnqueueAsync(agent, id, QueuedInputKind.FollowUp, "later", "id", Token);
        await stop.CancelAsync();
        Assert.Equal(RunStatus.Cancelled, (await execution).Run.Status);
        if (durable)
            other = await OpenAsync();
        var state = await other.ReadAsync(id, Token);
        Assert.Equal(later, Assert.Single(state.PendingInputs));
        Assert.Equal("claimed", ((TextBlock)state.Messages[^1].Content.Single()).Text);
        Assert.Single(model.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, id, "skip", Token));
        var resumed = await new AgentRunner(other).DrainAsync(agent, id, Token).ToListAsync(Token);
        Assert.Equal(RunStatus.Completed, Assert.Single(resumed.OfType<RunEnded>()).Result.Run.Status);
        Assert.Equal([agent.SystemInstructions, "ask", "first", "later"], Transcript(model.Requests[1]));
        Assert.Empty(await runner.DrainAsync(agent, id, Token).ToListAsync(Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleCommandDoesNotQueueCompetingInputs(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner);
        using var model = new ScriptedChatClient(Answer("done"));
        var agent = new AgentDefinition("id", "", model, limits: new(maxQueuedInputs: 0));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        await using var events = runner.StreamAsync(agent, id, "original", Token).GetAsyncEnumerator(Token);
        Assert.True(await events.MoveNextAsync());
        foreach (var kind in new[] { QueuedInputKind.Steering, QueuedInputKind.FollowUp })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new AgentRunner(other).EnqueueAsync(agent, id, kind, "replace", null, Token).AsTask());
        while (await events.MoveNextAsync()) { }
        var state = await owner.ReadAsync(id, Token);
        Assert.Empty(state.PendingInputs);
        Assert.Equal(RunStatus.Completed, Assert.Single(state.Runs).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedAcceptanceAndCompetingClaims(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner);
        var writer = new AgentRunner(other);
        using var model = new ScriptedChatClient(Answer("ok"));
        var agent = new AgentDefinition("id", "", model, limits: new(maxInputBytes: 4, maxQueuedInputs: 2, maxQueueBytes: 5));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.RunAsync(agent, id, "😀x", Token));
        await using (var events = runner.StreamAsync(agent, id, "ask", Token).GetAsyncEnumerator(Token))
        {
            Assert.True(await events.MoveNextAsync());
            Task<QueuedInput> Add(string text) => writer.EnqueueAsync(agent, id,
                QueuedInputKind.FollowUp, text, null, Token).AsTask();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Add("😀x"));
            await Add("😀");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Add("é"));
            await Add("a");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Add("x"));
            Assert.Equal(2, (await runner.ClearQueueAsync(id, Token)).Length);
            await Add("once");
        }
        var revision = (await owner.ReadAsync(id, Token)).Thread.Revision;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Compete(IQueuedAgentStore store)
        {
            await start.Task.WaitAsync(Token);
            InputClaim? claim;
            try { claim = await store.StartNextAsync(id, revision, new(), agent.Limits, Token); }
            catch (InvalidOperationException) { return false; }
            Assert.NotNull(claim);
            await store.CommitAsync(claim.Run with { Status = RunStatus.Cancelled }, claim.Lease.Revision, [], Token);
            return true;
        }
        var results = Task.WhenAll(Compete(owner), Compete(other));
        start.SetResult();
        Assert.Single(await results, success => success);
        var after = await other.ReadAsync(id, Token);
        Assert.Empty(after.PendingInputs);
        Assert.Equal(2, after.Messages.Length);
        Assert.Equal("once", after.Runs[^1].Input);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentWritersAndClearPartitionAcceptedPositions(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner);
        var writer = new AgentRunner(other);
        using var model = new ScriptedChatClient(Answer("ok"));
        var agent = new AgentDefinition("id", "", model);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var stream = runner.StreamAsync(agent, id, "ask", stop.Token).GetAsyncEnumerator(Token);
        Assert.True(await stream.MoveNextAsync());
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = Enumerable.Range(0, 8).Select(async index =>
        {
            await start.Task.WaitAsync(Token);
            return await (index % 2 == 0 ? runner : writer).EnqueueAsync(agent, id,
                index % 2 == 0 ? QueuedInputKind.Steering : QueuedInputKind.FollowUp, $"q{index}", null, Token);
        }).ToArray();
        var clear = Task.Run(async () =>
        {
            await start.Task.WaitAsync(Token);
            await stop.CancelAsync();
            return await writer.ClearQueueAsync(id, Token);
        }, Token);
        start.SetResult();
        var accepted = await Task.WhenAll(writes);
        var removed = await clear;
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(RunStatus.Cancelled, Assert.IsType<RunEnded>(stream.Current).Result.Run.Status);
        var pending = (await other.ReadAsync(id, Token)).PendingInputs;
        Assert.Equal(Enumerable.Range(0, 8).Select(i => (long)i), accepted.Select(i => i.Position).Order());
        Assert.Equal(accepted.OrderBy(i => i.Position), removed.Concat(pending));
        Assert.Empty(model.Requests);
    }

    [Fact(Timeout = 30000)]
    public async Task StricterOwnerRejectsOversizeClaimWithoutStrandingLease()
    {
        var gate = new ChatBarrier();
        var store = await OpenAsync();
        var runner = new AgentRunner(store);
        using var model = new ScriptedChatClient(Answer("one", gate));
        var agent = new AgentDefinition("id", "", model, limits: new(maxInputBytes: 3));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var result = runner.RunAsync(agent, id, "ask", Token);
        try
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            await new AgentRunner(await OpenAsync()).EnqueueAsync(new("id", "", model), id,
                QueuedInputKind.Steering, "longer", null, Token);
        }
        finally { gate.Release(); }
        Assert.Equal(RunFailure.Limit, (await result).Run.Failure);
        var after = await store.ReadAsync(id, Token);
        Assert.Null(after.Thread.ActiveRunId);
        Assert.Equal("longer", Assert.Single(after.PendingInputs).Text);
        Assert.Single(model.Requests);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearRacingClaimHasExactlyOneWinner(bool durable)
    {
        var (owner, other) = await StoresAsync(durable);
        var runner = new AgentRunner(owner);
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer("one", gate), Answer("two"));
        var agent = new AgentDefinition("id", "", model);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var execution = runner.RunAsync(agent, id, "ask", Token);
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var item = await runner.EnqueueAsync(agent, id, QueuedInputKind.Steering, "race", null, Token);
        gate.Release();
        var cleared = await other.ClearQueueAsync(id, Token);
        Assert.Equal(RunStatus.Completed, (await execution).Run.Status);
        var state = await owner.ReadAsync(id, Token);
        Assert.Empty(state.PendingInputs);
        if (cleared.IsEmpty)
        {
            Assert.Equal([agent.SystemInstructions, "ask", "one", "race"], Transcript(model.Requests[1]));
            Assert.Equal(4, state.Messages.Length);
        }
        else
        {
            Assert.Equal(item, Assert.Single(cleared));
            Assert.Single(model.Requests);
            Assert.Equal(2, state.Messages.Length);
        }
    }

    [Fact]
    public async Task SerialRunCapLeavesRestPending()
    {
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        using var model = new ScriptedChatClient(Answer("one"), Answer("two"));
        var agent = new AgentDefinition("id", "", model, limits: new(maxQueuedRuns: 1));
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        int starts = 0;
        await foreach (var item in runner.StreamAsync(agent, id, "ask", Token))
        {
            if (item is RunStarted && ++starts == 1)
                foreach (var text in new[] { "first", "second" })
                    await runner.EnqueueAsync(agent, id, QueuedInputKind.FollowUp, text, null, Token);
        }
        Assert.Equal(2, starts);
        Assert.Equal(2, model.Requests.Length);
        Assert.Equal("second", Assert.Single((await store.ReadAsync(id, Token)).PendingInputs).Text);
    }
}
