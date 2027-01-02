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
                alive = await lease.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (SELECT FROM pg_locks WHERE pid = pg_backend_pid()
                        AND locktype = 'advisory' AND objid = 702315 AND granted) AS "Value"
                    """).SingleAsync(timeout.Token);
            }
            catch (NpgsqlException) { }
            Assert.False(alive);
            await using var fresh = await store.OpenAsync(stamp);
            var persisted = await fresh.Set<TaskRunRow>().SingleAsync(t => t.Run == run);
            Assert.Equal(task.OwnerNonce, persisted.OwnerNonce);
            CheckStale(persisted, task.OwnerNonce, alive);
            return;
        }

        Assert.Equal("recover", mode);
        await using var writer = await store.OpenAsync(stamp);
        await using var tx = await OwnershipProbe.EnterAsync(writer);
        var current = await writer.Set<TaskRunRow>().SingleAsync(t => t.Run == run);
        RelationalCheckpoint.RequireOwner(current, task.OwnerNonce, leased: true);
        var call = await writer.ToolInvocations.SingleAsync(t => t.RunId == run);
        Assert.Equal(InvocationStatus.Executing, call.Status);
        Assert.Null(call.Result);
        current.OwnerNonce = Guid.NewGuid();
        current.EffectHold = true;
        call.Status = RelationalCheckpoint.Result(call.Status, error: true);
        await writer.SaveChangesAsync();
        await tx.CommitAsync();
        await using var check = await store.OpenAsync(stamp);
        var changed = await check.Set<TaskRunRow>().SingleAsync(t => t.Run == run);
        CheckStale(changed, task.OwnerNonce, leased: true);
        await CheckHoldAsync(check);
    }

    private static void CheckStale(TaskRunRow task, Guid nonce, bool leased) =>
        Assert.Throws<InvalidOperationException>(() => RelationalCheckpoint.RequireOwner(task, nonce, leased));

    internal static async Task CheckHoldAsync(Probe db)
    {
        var run = CommitLoss.Run;
        var call = await db.ToolInvocations.SingleAsync(t => t.RunId == run);
        Assert.Equal(InvocationStatus.Uncertain, call.Status);
        Assert.Null(call.Result);
        Assert.True((await db.Set<TaskRunRow>().SingleAsync(t => t.Run == run)).EffectHold);
        Assert.Equal("Executing", (await db.Set<StampRow>().SingleAsync(t => t.Run == run)).Kind);
        Assert.Throws<InvalidOperationException>(() => RelationalCheckpoint.Begin([call], call.CallId, false,
            static () => new InvalidOperationException()));
    }
}
