using System.Collections.Immutable;

namespace AgentFletch.UnitTests;

public class InMemoryAgentStoreTests
{
    private readonly IAgentStore _store = new InMemoryAgentStore();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Run NewRun(AgentThread thread, string input = "hello") =>
        new(Guid.NewGuid(), thread.Id, input, RunStatus.Created);

    private static AgentMessage Reply(Run run, long ordinal) =>
        new(run.ThreadId, run.Id, ordinal, DateTimeOffset.UtcNow, MessageRole.Assistant, [new TextBlock("ok")]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentStartsPublishOnlyAcceptedInput(bool sameThread)
    {
        var runner = new AgentRunner(_store);
        var first = await runner.CreateThreadAsync("one", Token);
        var second = sameThread ? first : await runner.CreateThreadAsync("two", Token);
        using var barrier = new Barrier(2);
        var token = Token;

        Task<Run?> Race(Run run) => Task.Run<Run?>(async () =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10), token))
                throw new TimeoutException();
            try
            {
                await _store.StartRunAsync(run, 0, token);
                return run;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }, token);

        var results = await Task.WhenAll(Race(NewRun(first, "a")), Race(NewRun(second, "b")));
        var accepted = results.OfType<Run>().ToArray();
        Assert.Equal(sameThread ? 1 : 2, accepted.Length);
        foreach (var run in accepted)
        {
            var snapshot = await _store.ReadAsync(run.ThreadId, token);
            var original = run.ThreadId == first.Id ? first : second;
            Assert.Equal(original with { Revision = 1, ActiveRunId = run.Id }, snapshot.Thread);
            Assert.Equal(run with { Status = RunStatus.Running }, Assert.Single(snapshot.Runs));
            var input = Assert.Single(snapshot.Messages);
            Assert.Equal((run.ThreadId, run.Id, 0L, MessageRole.User),
                (input.ThreadId, input.RunId, input.Ordinal, input.Role));
            Assert.Equal(run.Input, Assert.IsType<TextBlock>(Assert.Single(input.Content)).Text);
        }
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Cancelled)]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Interrupted)]
    public async Task OnlyTerminalCommitReleasesAndOldSnapshotsStayStable(RunStatus status)
    {
        var thread = await _store.CreateThreadAsync("id", Token);
        var run = NewRun(thread);
        await _store.StartRunAsync(run, 0, Token);
        var initial = await _store.ReadAsync(thread.Id, Token);
        var running = run with { Status = RunStatus.Running, ModelCalls = 1 };
        var checkpoint = await _store.CommitAsync(running, 1, [Reply(run, 1)], Token);
        Assert.Equal(run.Id, checkpoint.ActiveRunId);
        var next = NewRun(thread);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.StartRunAsync(next, 2, Token).AsTask());

        var terminal = running with { Status = status, Failure = status == RunStatus.Failed ? RunFailure.Model : null };
        var released = await _store.CommitAsync(terminal, 2, [Reply(run, 2), Reply(run, 3)], Token);
        Assert.Null(released.ActiveRunId);
        Assert.Equal(3, released.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.CommitAsync(terminal, 3, [], Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.StartRunAsync(run, 3, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.StartRunAsync(next, 2, Token).AsTask());
        await _store.StartRunAsync(next, 3, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.CommitAsync(terminal, 4, [], Token).AsTask());

        Assert.Single(initial.Messages);
        Assert.Equal(run with { Status = RunStatus.Running }, Assert.Single(initial.Runs));
        Assert.Equal(1, initial.Thread.Revision);
        var final = await _store.ReadAsync(thread.Id, Token);
        Assert.Equal(thread with { Revision = 4, ActiveRunId = next.Id }, final.Thread);
        Assert.Equal([terminal, next with { Status = RunStatus.Running }], final.Runs.ToArray());
        Assert.Equal([0L, 1, 2, 3, 4], final.Messages.Select(m => m.Ordinal));
        Assert.Equal(next.Id, final.Messages[^1].RunId);
        Assert.Empty(final.PendingInputs);
    }

    [Fact]
    public async Task InvalidBatchesAndUpdatesLeaveOwnerAndTranscriptUnchanged()
    {
        var thread = await _store.CreateThreadAsync("id", Token);
        var other = await _store.CreateThreadAsync("other", Token);
        var run = NewRun(thread);
        await _store.StartRunAsync(run, 0, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _store.StartRunAsync(run with { ThreadId = other.Id }, 0, Token).AsTask());
        var foreign = NewRun(other);
        await _store.StartRunAsync(foreign, 0, Token);
        var before = await _store.ReadAsync(thread.Id, Token);
        var otherBefore = await _store.ReadAsync(other.Id, Token);
        var end = run with { Status = RunStatus.Completed };
        var valid = Reply(run, 1);

        Task Commit(Run update, ImmutableArray<AgentMessage> messages, long revision = 1) =>
            _store.CommitAsync(update, revision, messages, Token).AsTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(end, [valid], 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(end with { Id = foreign.Id }, []));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Commit(end with { ThreadId = other.Id }, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(run, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end with { Status = (RunStatus)99 }, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end with { Input = "changed" }, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end with { ToolCalls = -1 }, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end with { Failure = RunFailure.Model }, []));
        var user = new AgentMessage(thread.Id, run.Id, 1, DateTimeOffset.UtcNow, MessageRole.User, [new TextBlock("extra")]);
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [user]));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [valid, valid]));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [Reply(run, 0)]));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [Reply(run, 2)]));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [valid, Reply(run with { Id = foreign.Id }, 2)]));
        await Assert.ThrowsAsync<ArgumentException>(() => Commit(end, [Reply(run with { ThreadId = other.Id }, 1)]));
        Assert.Equal(before, await _store.ReadAsync(thread.Id, Token));
        Assert.Equal(otherBefore, await _store.ReadAsync(other.Id, Token));
    }

    [Fact]
    public async Task CancellationDoesNotReserveAnIdOrReleaseALease()
    {
        var cancelled = new CancellationToken(true);
        var thread = await _store.CreateThreadAsync("id", Token);
        var run = NewRun(thread);
        var end = run with { Status = RunStatus.Cancelled };
        var empty = await _store.ReadAsync(thread.Id, Token);
        await Assert.ThrowsAsync<ArgumentException>(() => _store.StartRunAsync(end, 0, Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.StartRunAsync(run, 0, cancelled).AsTask());
        Assert.Equal(empty, await _store.ReadAsync(thread.Id, Token));
        await _store.StartRunAsync(run, 0, Token);
        var active = await _store.ReadAsync(thread.Id, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _store.CommitAsync(end, 1, [Reply(run, 1)], cancelled).AsTask());
        Assert.Equal(active, await _store.ReadAsync(thread.Id, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.StartRunAsync(NewRun(thread), 1, Token).AsTask());
        Assert.Null((await _store.CommitAsync(end, 1, [], Token)).ActiveRunId);
    }
}
