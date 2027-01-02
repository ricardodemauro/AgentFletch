using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AgentFletch.IntegrationTests;

// A lost acknowledgement is not permission to perform the effect.
// Only the winning, acknowledged Pending -> Executing transition can dispatch.
internal sealed class CheckpointRace(
    Func<Task<ConversationModel>> open,
    Func<ConversationModel, Task<IDbContextTransaction>> enter,
    Func<StampRow, Task<bool>> prove,
    Func<ConversationModel, Task> observeWait)
{
    private static readonly Guid Run = new("cbc8bf4a-68aa-48f7-b81e-1e42d8a42150");
    private static readonly Guid ThreadId = new("cb76b36d-5025-4628-86c4-764f0c845c35");
    private readonly Guid _owner = Guid.NewGuid();
    private int _effects;

    internal async Task ExerciseAsync()
    {
        await using var db = await open();
        var prior = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        db.Threads.Add(new ThreadRow { Id = ThreadId, AgentId = "Fixture", CreatedUtc = now, UpdatedUtc = now });
        db.Runs.Add(new RunRow { Id = Run, ThreadId = ThreadId, Input = "fixture", Status = RunStatus.Running, StartedUtc = now });
        db.Add(new TaskRootRow { Root = ThreadId, Policy = "{}" });
        db.Add(new MemberRow { Root = ThreadId, Thread = ThreadId });
        db.Add(new TaskRunRow { Run = Run, Root = ThreadId, Thread = ThreadId, Episode = Guid.NewGuid(), OwnerNonce = prior });
        db.ToolInvocations.Add(new InvocationRow { RunId = Run, CallId = "probe", Name = "fixture", Arguments = "{}", RequestedUtc = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await using var stale = await open();
        var old = await stale.Set<TaskRunRow>().SingleAsync(t => t.Run == Run);
        await using (var claim = await enter(db))
        {
            var current = await db.Set<TaskRunRow>().SingleAsync(t => t.Run == Run);
            current.OwnerNonce = _owner;
            await db.SaveChangesAsync();
            await claim.CommitAsync();
        }
        old.StopRequested = true;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchAsync(prior));

        // Hold a writer before commit. A proof read must wait even though an earlier
        // non-locking snapshot would not find the uncommitted operation.
        foreach (bool commit in new[] { false, true })
        {
            await using var writer = await open();
            await using var tx = await enter(writer);
            var root = await writer.Set<TaskRootRow>().SingleAsync(r => r.Root == ThreadId);
            var mark = new StampRow
            {
                Operation = Guid.NewGuid(),
                Root = ThreadId,
                Run = Run,
                Kind = "Checkpoint",
                ChangeSequence = ++root.ChangeSequence,
                Digest = "synthetic",
                Revision = 0
            };
            writer.Add(mark);
            await writer.SaveChangesAsync();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = Task.Run(async () =>
            {
                started.SetResult();
                return await prove(mark);
            }, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            await observeWait(writer);
            Assert.False(result.IsCompleted);
            if (commit) await tx.CommitAsync();
            else await tx.RollbackAsync();
            Assert.Equal(commit, await result);
            if (commit)
            {
                mark.Digest = "altered";
                await Assert.ThrowsAsync<InvalidDataException>(() => prove(mark));
            }
        }

        var token = TestContext.Current.CancellationToken;
        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => DispatchAsync(_owner), token)));
        Assert.Single(attempts, won => won);
        Assert.Equal(1, _effects);
        Assert.False(await DispatchAsync(_owner));
        Assert.Equal(1, _effects);
    }

    private async Task<bool> DispatchAsync(Guid nonce)
    {
        await using var db = await open();
        await using var tx = await enter(db);
        var owner = await db.Set<TaskRunRow>().SingleAsync(t => t.Run == Run);
        var tool = await db.ToolInvocations.SingleAsync(t => t.RunId == Run);
        RelationalCheckpoint.RequireOwner(owner, nonce, leased: true);
        if (owner.EffectHold || tool.Status != InvocationStatus.Pending) return false;
        RelationalCheckpoint.Begin([tool], tool.CallId, owner.StopRequested, static () => new InvalidOperationException());
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        Interlocked.Increment(ref _effects);

        // External action happened, completion lost. Fresh inspection quarantines the call.
        await using var recovery = await open();
        await using var barrier = await enter(recovery);
        var interrupted = await recovery.ToolInvocations.SingleAsync(t => t.RunId == Run);
        Assert.Equal(InvocationStatus.Executing, interrupted.Status);
        interrupted.Status = RelationalCheckpoint.Result(interrupted.Status, error: true);
        (await recovery.Set<TaskRunRow>().SingleAsync(t => t.Run == Run)).EffectHold = true;
        await recovery.SaveChangesAsync();
        await barrier.CommitAsync();
        return true;
    }

    internal static async Task ReopenAsync(ConversationModel db)
    {
        Assert.True((await db.Set<TaskRunRow>().SingleAsync(t => t.Run == Run)).EffectHold);
        Assert.Equal(InvocationStatus.Uncertain, (await db.ToolInvocations.SingleAsync(t => t.RunId == Run)).Status);
        Assert.Equal(1, await db.Set<StampRow>().CountAsync(t => t.Root == ThreadId && t.Kind == "Checkpoint"));
    }
}
