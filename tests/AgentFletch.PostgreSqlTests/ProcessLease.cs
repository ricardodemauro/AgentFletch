using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

// server.sh runs these stages in separate processes. A free database lock
// alone is never sufficient to take over work after the server restarts.
internal static class ProcessLease
{
    private static Task<bool> ClaimAsync(Probe lease) => lease.Database.SqlQueryRaw<bool>(
        """SELECT pg_try_advisory_lock(702315) AS "Value" """).SingleAsync();

    private static Task<bool> HeldAsync(Probe lease, CancellationToken token) =>
        lease.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_locks WHERE pid = pg_backend_pid()
                AND locktype = 'advisory' AND classid = 0 AND objid = 702315 AND objsubid = 1 AND granted) AS "Value"
            """).SingleAsync(token);

    internal static async Task ExerciseAsync(string root, Bootstrap store, string stamp, string mode)
    {
        await using var lease = await store.OpenAsync(stamp);
        Assert.True(await ClaimAsync(lease));
        var run = CommitLoss.Run;
        var released = Path.Join(root, "inspected");
        if (mode == "inspect")
        {
            var busy = Assert.Throws<InvalidOperationException>(() => RunLeaseFile.Acquire(root, run));
            Assert.IsType<IOException>(busy.InnerException);
            await using var signal = new FileStream(released, FileMode.CreateNew);
            return;
        }

        using var file = RunLeaseFile.Acquire(root, run);
        Assert.True(await HeldAsync(lease, TestContext.Current.CancellationToken));
        var task = await lease.Set<TaskRunRow>().AsNoTracking().SingleAsync(t => t.Run == run);
        if (mode == "hold")
        {
            using (new FileStream(Path.Join(root, "holding"), FileMode.CreateNew)) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!File.Exists(released)) await Task.Delay(50, timeout.Token);

            // The server restarted. Do not reconnect this lease or infer ownership
            // from the run file or still-matching nonce.
            var alive = false;
            try
            {
                alive = await HeldAsync(lease, timeout.Token);
            }
            // EF may wrap the broken socket in its transient failure exception.
            // Neither form permits retrying or replacing the lost session.
            catch (NpgsqlException error) when (error.IsTransient) { }
            catch (InvalidOperationException error) when (error.InnerException is NpgsqlException { IsTransient: true }) { }
            timeout.Token.ThrowIfCancellationRequested();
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
        await using var writer = await store.OpenAsync(stamp);
        await using var tx = await OwnershipProbe.EnterAsync(writer);
        var header = await writer.Threads.SingleAsync(t => t.Id == task.Thread);
        var interrupted = (await writer.Runs.SingleAsync(r => r.Id == run)).Snapshot() with { Status = RunStatus.Interrupted };
        var call = await writer.ToolInvocations.SingleAsync(t => t.RunId == run);
        Assert.Equal(InvocationStatus.Executing, call.Status);
        Assert.Null(call.Result);
        header.UpdatedUtc = DateTimeOffset.UtcNow;
        var result = new ToolResultBlock(call.CallId, call.Name, "Interrupted. External outcome unknown. Do not retry.", true);
        var held = await HeldAsync(lease, TestContext.Current.CancellationToken);
        await RelationalCheckpoint.TerminateAsync(writer, header, task.Root, interrupted, 1,
            [new(task.Thread, run, 1, header.UpdatedUtc, MessageRole.Tool, [result])],
            owner =>
            {
                RelationalCheckpoint.RequireOwner(owner, task.OwnerNonce, held);
                Assert.Equal(0, header.Revision);
                owner.EffectHold = true;
            }, TestContext.Current.CancellationToken);
        Assert.Equal(InvocationStatus.Uncertain, call.Status);
        await writer.SaveChangesAsync();
        await tx.CommitAsync();
        await using var check = await store.OpenAsync(stamp);
        await CheckHoldAsync(check);
        var closed = await check.Threads.SingleAsync(t => t.Id == task.Thread);
        await Assert.ThrowsAsync<InvalidDataException>(() => RelationalCheckpoint.TerminateAsync(
            check, closed, task.Root, interrupted, 1, [], _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken));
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
        Assert.True((await db.Set<TaskRunRow>().SingleAsync(t => t.Run == run)).EffectHold);
        Assert.Equal("Executing", (await db.Set<StampRow>().SingleAsync(t => t.Run == run)).Kind);
        Assert.Throws<InvalidOperationException>(() => RelationalCheckpoint.Begin([call], call.CallId, false,
            static () => new InvalidOperationException()));
    }
}
