using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

// server.sh runs these stages in separate processes. A free database lock
// alone is never sufficient to take over work after the server restarts.
internal static class ProcessLease
{
    internal static async Task ExerciseAsync(string root, Bootstrap store, string stamp, string mode)
    {
        await using var lease = await store.OpenAsync(stamp);
        var token = TestContext.Current.CancellationToken;
        using var host = new HostFence(lease);
        var run = CommitLoss.Run;
        var released = Path.Join(root, "inspected");
        if (mode == "inspect")
        {
            // A free PostgreSQL session after restart does not prove the old
            // process or an external effect has stopped. Refuse ordinary startup.
            await HostFence.RequireEpochAsync(lease, 1, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(null, token));
            var busy = Assert.Throws<InvalidOperationException>(() => RunLeaseFile.Acquire(root, run));
            Assert.IsType<IOException>(busy.InnerException);
            await using var signal = new FileStream(released, FileMode.CreateNew);
            return;
        }

        using var file = RunLeaseFile.Acquire(root, run);
        await host.StartAsync(mode == "hold" ? null : 1, token);
        await using (var competing = await store.OpenAsync(stamp))
        {
            using var other = new HostFence(competing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.StartAsync(mode == "hold" ? 1 : 2, token));
        }
        var task = await lease.Set<TaskRunRow>().AsNoTracking().SingleAsync(t => t.Run == run);
        if (mode == "hold")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var monitor = host.MonitorAsync(timeout.Token);
            var pending = Task.Delay(Timeout.Infinite, host.Lost);
            using (new FileStream(Path.Join(root, "holding"), FileMode.CreateNew)) { }
            await monitor;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            while (!File.Exists(released)) await Task.Delay(50, timeout.Token);
            var alive = !host.Lost.IsCancellationRequested;
            var attempted = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.WriteAsync((_, _) =>
            {
                attempted = true;
                return Task.FromResult(true);
            }, token).AsTask());
            Assert.False(attempted);
            Assert.False(alive);
            await using var fresh = await store.OpenAsync(stamp);
            var persisted = await fresh.Set<TaskRunRow>().SingleAsync(t => t.Run == run);
            Assert.Equal(task.OwnerNonce, persisted.OwnerNonce);
            CheckStale(persisted, task.OwnerNonce, alive);
            await using var barrier = await OwnershipProbe.EnterAsync(fresh);
            var thread = await fresh.Threads.SingleAsync(t => t.Id == task.Thread);
            var terminal = (await fresh.Runs.SingleAsync(r => r.Id == run)).Snapshot() with { Status = RunStatus.Completed };
            var success = new ToolResultBlock("loss", "fixture", "done", false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RelationalCheckpoint.TerminateAsync(
                fresh, thread, task.Root, terminal, 1,
                [new(task.Thread, run, 1, DateTimeOffset.UtcNow, MessageRole.Tool, [success])],
                o => RelationalCheckpoint.RequireOwner(o, task.OwnerNonce, alive), timeout.Token));
            Assert.False(fresh.ChangeTracker.HasChanges());
            return;
        }

        Assert.Equal("recover", mode);
        var adapter = new RecoveryStore(store, stamp, host);
        await adapter.RecoverAsync(false, TestContext.Current.CancellationToken);
        await using var check = await store.OpenAsync(stamp);
        await HostFence.RequireEpochAsync(check, 2, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HostFence.RequireEpochAsync(check, 1, token));
        await CheckHoldAsync(check);
    }

    private static void CheckStale(TaskRunRow task, Guid nonce, bool leased) =>
        Assert.Throws<InvalidOperationException>(() => RelationalCheckpoint.RequireOwner(task, nonce, leased));

    internal static async Task CheckHoldAsync(Probe db)
    {
        var run = CommitLoss.Run;
        var call = await db.ToolInvocations.SingleAsync(t => t.RunId == run);
        Assert.Equal(InvocationStatus.Uncertain, call.Status);
        var terminal = await db.Runs.SingleAsync(r => r.Id == run);
        Assert.Equal(RunStatus.Interrupted, terminal.Status);
        Assert.NotNull(terminal.EndedUtc);
        var thread = await db.Threads.SingleAsync(t => t.Id == terminal.ThreadId);
        Assert.Null(thread.ActiveRunId);
        Assert.Equal(1, thread.Revision);
        Assert.Equal(thread.Revision, terminal.Revision);
        var messages = await db.Messages.Where(m => m.RunId == run).OrderBy(m => m.Ordinal).ToArrayAsync();
        Assert.Equal(2, messages.Length);
        var request = Assert.IsType<ToolCallBlock>(Assert.Single(Transcript.Read(messages[0]).Content));
        var result = Assert.IsType<ToolResultBlock>(Assert.Single(Transcript.Read(messages[1]).Content));
        Assert.True(result.IsError);
        Assert.Equal(request.CallId, result.CallId);
        Assert.Equal(request.Name, result.Name);
        Assert.Equal(Transcript.EncodeResult(result), call.Result);
        var owner = await db.Set<TaskRunRow>().SingleAsync(t => t.Run == run);
        Assert.True(owner.EffectHold);
        var root = await db.Set<TaskRootRow>().SingleAsync(t => t.Root == owner.Root);
        Assert.True(root.Paused);
        Assert.Equal(1, root.Version);
        Assert.Equal(2, root.ChangeSequence);
        var stamps = await db.Set<StampRow>().Where(t => t.Run == run).OrderBy(t => t.ChangeSequence).ToArrayAsync();
        Assert.Equal(["Executing", "Recover"], stamps.Select(x => x.Kind));
        Assert.Equal(owner.RecoveryOperation, stamps[1].Operation);
        Assert.NotNull(stamps[1].ObservationDigest);
        Assert.Equal(terminal.Revision, stamps[1].Revision);
        Assert.Throws<InvalidOperationException>(() => RelationalCheckpoint.Begin([call], call.CallId, false,
            static () => new InvalidOperationException()));
    }
}
