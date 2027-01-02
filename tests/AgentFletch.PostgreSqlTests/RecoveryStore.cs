using System.Collections.Immutable;
using System.Data;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

// Recovery-only adapter for the single root in the disposable database. No
// child ledger or dispatch surface. Only the process owning both locks can write.
internal sealed class RecoveryStore(Bootstrap store, string stamp, HostFence? host = null) : IPersistentTaskStore
{
    private TaskChange? _written;

    private static AgentRegistry Registry(ScriptedChatClient client) => new([new(new AgentDefinition("Loss", "", client))]);
    internal static string Policy
    {
        get
        {
            using var client = new ScriptedChatClient();
            return new LinkedPolicy(Registry(client), [], new()).Identity;
        }
    }

    internal async Task RecoverAsync(bool reopen, CancellationToken token)
    {
        using var client = new ScriptedChatClient();
        var runner = AgentRunner.CreateLinked(this, Registry(client), []);
        var root = CommitLoss.Root;
        await runner.AttachTaskRootAsync(root, token);
        if (!reopen)
        {
            var observed = await runner.InspectTaskRunAsync(root, root, token);
            var operation = Guid.NewGuid();
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RecoverTaskRunAsync(
                observed with { OwnerNonce = Guid.NewGuid() }, operation, token).AsTask());
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RecoverTaskRunAsync(observed, operation, cancelled.Token).AsTask());
            Assert.False(await OperationUsedAsync(operation, token));
            var interrupted = await runner.RecoverTaskRunAsync(observed, operation, token);
            Assert.Equal(RunStatus.Interrupted, interrupted.Status);
            var written = Assert.IsType<TaskChange>(_written);
            Assert.True(await ProveAsync(written));
            Assert.False(await ProveAsync(written with { Operation = Guid.NewGuid() }));
            await Assert.ThrowsAsync<InvalidDataException>(() => ProveAsync(written with
            {
                Recovery = observed with { OwnerNonce = Guid.NewGuid() }
            }).AsTask());
            Assert.Equal(interrupted, await runner.RecoverTaskRunAsync(observed, operation, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RecoverTaskRunAsync(
                observed with { OwnerNonce = Guid.NewGuid() }, operation, token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.RecoverTaskRunAsync(observed, Guid.NewGuid(), token).AsTask());
        }
        var hold = Assert.Single(await runner.InspectTaskEffectHoldsAsync(root, token));
        Assert.Equal(CommitLoss.Run, hold.RunId);
        Assert.Equal(InvocationStatus.Uncertain, Assert.Single(hold.Invocations).Status);
        Assert.Empty(client.Requests);
    }

    public async ValueTask<TaskView> ReadViewAsync(Guid root, CancellationToken token)
    {
        if (root != CommitLoss.Root) throw new NotSupportedException();
        await using var db = await store.OpenAsync(stamp);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var header = await db.Set<TaskRootRow>().SingleAsync(x => x.Root == root, token);
        if (header.NextCreation != 0 || header.NextAdmission != 0 || header.NextPosition != 0 ||
            await db.QueuedInputs.AnyAsync(x => x.ThreadId == root, token)) throw new NotSupportedException();
        var owner = await db.Set<TaskRunRow>().SingleAsync(x => x.Root == root && x.Thread == root, token);
        var row = await db.Runs.SingleAsync(x => x.ThreadId == root, token);
        if (row.Id != CommitLoss.Run || owner.Run != row.Id) throw new InvalidDataException();
        var thread = await db.Threads.SingleAsync(x => x.Id == root, token);
        var messages = await db.Messages.Where(x => x.ThreadId == root).OrderBy(x => x.Ordinal).ToListAsync(token);
        var calls = await db.ToolInvocations.Where(x => x.RunId == row.Id).OrderBy(x => x.Position).ToListAsync(token);
        var snapshot = new ThreadSnapshot(thread.Snapshot(), [.. messages.Select(Transcript.Read)], [row.Snapshot()])
        {
            LinkedRootId = root,
            Invocations = [.. calls.Select(Transcript.Read)]
        };
        var image = new TaskImage
        {
            Version = header.Version,
            Sequence = header.ChangeSequence,
            Policy = header.Policy,
            Wake = new(header.WakeCompletion, header.WakeClarification),
            Paused = header.Paused,
            Owners = ImmutableDictionary<Guid, TaskOwner>.Empty.Add(row.Id,
                new(root, owner.OwnerNonce, owner.Episode, row.Revision, owner.AtQueueCap)),
            Holds = owner.EffectHold ? [row.Id] : [],
            Stops = owner.StopRequested ? [row.Id] : []
        };
        if (owner.RecoveryOperation is Guid operation)
        {
            var proof = await db.Set<StampRow>().SingleAsync(x => x.Root == root && x.Operation == operation &&
                x.Run == row.Id && x.Kind == "Recover", token);
            if (proof.ObservationDigest == null || proof.Revision != row.Revision || !header.Paused)
                throw new InvalidDataException();
            image = image with { Recoveries = image.Recoveries.Add(operation, proof.ObservationDigest) };
        }
        return new(image, ImmutableDictionary<Guid, ThreadSnapshot>.Empty.Add(root, snapshot));
    }

    public async ValueTask<bool> ApplyAsync(TaskChange change, CancellationToken token)
    {
        if (change.RootId != CommitLoss.Root || change.Recovery is not { } recovery ||
            change.Terminal is not { Status: RunStatus.Interrupted } terminal || terminal.Id != CommitLoss.Run ||
            change.Expected == null || change.Next.Nodes.Count != 0) throw new NotSupportedException();
        if (host == null) throw new InvalidOperationException();
        var committed = await host.WriteAsync(async (db, token) =>
        {
            var header = await db.Set<TaskRootRow>().SingleAsync(x => x.Root == change.RootId, token);
            if (header.Version != change.ExpectedVersion || header.ChangeSequence != recovery.ChangeSequence ||
                await db.Set<StampRow>().AnyAsync(x => x.Operation == change.Operation, token)) return false;
            var thread = await db.Threads.SingleAsync(x => x.Id == change.RootId, token);
            thread.UpdatedUtc = DateTimeOffset.UtcNow;
            await RelationalCheckpoint.TerminateAsync(db, thread, change.RootId, terminal, change.Expected.Messages.Length,
                change.InterruptedPairs, owner =>
                {
                    RelationalCheckpoint.RequireOwner(owner, recovery.OwnerNonce, !host.Lost.IsCancellationRequested);
                    if (thread.Revision != recovery.Revision || owner.RecoveryOperation != null)
                        throw new InvalidOperationException();
                    TaskTransition.UpdateOwner(owner, change);
                }, token);
            TaskTransition.Advance(header, change.Next);
            db.Add(TaskTransition.Evidence(change));
            await db.SaveChangesAsync(token);
            return true;
        }, token);
        if (committed) _written = change;
        return committed;
    }

    public async ValueTask<bool> ProveAsync(TaskChange change)
    {
        await using var db = await store.OpenAsync(stamp);
        await using var tx = await OwnershipProbe.EnterAsync(db);
        var actual = await db.Set<StampRow>().SingleOrDefaultAsync(x => x.Operation == change.Operation);
        if (actual == null) return false;
        TaskTransition.Verify(actual, change);
        return true;
    }

    public async ValueTask<bool> OperationUsedAsync(Guid operation, CancellationToken token)
    {
        await using var db = await store.OpenAsync(stamp);
        return await db.Set<StampRow>().AnyAsync(x => x.Operation == operation, token);
    }

    public async ValueTask<ThreadSnapshot> ReadAsync(Guid id, CancellationToken token) => (await ReadViewAsync(id, token)).Threads[id];
    public ValueTask<long> SequenceAsync(Guid root, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<bool> ForeignAsync(Guid root, Guid id, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<ImmutableHashSet<Guid>> StoppedAsync(Guid root, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<TaskState> ReadTasksAsync(Guid root, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<AgentThread> StartRunAsync(Run run, long revision, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<AgentThread> BeginToolAsync(Guid thread, Guid run, long revision, string call, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<AgentThread> CommitAsync(Run run, long revision, ImmutableArray<AgentMessage> messages, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<QueuedInput> EnqueueAsync(Guid thread, string agent, QueuedInputKind kind, string text, string? command, RunLimits limits, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<QueuedInput> EnqueueAsync(Guid thread, string agent, QueuedInputKind kind, string text, string? command, RunLimits limits, QueueCondition condition, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid thread, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid thread, QueueCondition condition, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<InputClaim?> StartNextAsync(Guid thread, long revision, QueueModes modes, RunLimits limits, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final, QueueMode mode, RunLimits limits, CancellationToken token) => throw new NotSupportedException();
}
