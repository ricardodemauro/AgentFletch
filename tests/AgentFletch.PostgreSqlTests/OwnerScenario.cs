using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Net.Sockets;
using System.Text.Json;

namespace AgentFletch.PostgreSqlTests;

internal static class OwnerScenario
{
    private const string Agent = "OwnerProbe";

    internal static async Task RunAsync(Bootstrap store, string root, string mode, string stamp)
    {
        await using var observer = await store.OpenAsync(stamp);
        if (mode == "hold")
        {
            await using (var file = new FileStream(Path.Join(root, "installation"), FileMode.CreateNew))
                await file.WriteAsync(Guid.NewGuid().ToByteArray());
            await HoldAsync(store, root, stamp);
            return;
        }

        var journal = await observer.Set<OwnerEntry>().OrderBy(x => x.Sequence).ToArrayAsync();
        var first = journal[0];
        Assert.Equal(1, first.Sequence);
        Assert.False(first.Inspection);
        if (mode is "contend" or "orphan")
        {
            Assert.Single(journal);
            Assert.Equal(mode == "orphan", await OwnerSession.TryDatabaseLockAsync(observer));
            await Assert.ThrowsAsync<IOException>(() => OwnerSession.AcquireAsync(store, stamp, root, first));
            return;
        }

        Assert.Equal("x", await File.ReadAllTextAsync(Path.Join(root, "effect")));
        var thread = await observer.Threads.SingleAsync(t => t.AgentId == Agent);
        Assert.Equal(first.RunId, thread.ActiveRunId);
        Assert.False(await observer.QueuedInputs.AnyAsync(i => i.ThreadId == thread.Id));
        var call = await observer.ToolInvocations.SingleAsync(i => i.RunId == first.RunId);
        Assert.Null(call.Result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => OwnerSession.AcquireAsync(store, stamp, root));
        if (mode == "inspect")
        {
            Assert.Single(journal);
            Assert.Equal(InvocationStatus.Executing, call.Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnerSession.AcquireAsync(store, stamp, root, first with { Nonce = Guid.NewGuid() }));
            await using var inspection = await OwnerSession.AcquireAsync(store, stamp, root, first);
            await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchAsync(inspection, root));
            return;
        }

        Assert.Equal(2, journal.Length);
        Assert.Equal(2, journal[1].Sequence);
        Assert.True(journal[1].Inspection);
        Assert.Equal(first.Installation, journal[1].Installation);
        Assert.NotEqual(first.Nonce, journal[1].Nonce);
        Assert.Equal(first.RunId, journal[1].RunId);
        Assert.Equal(InvocationStatus.Uncertain, call.Status);
        foreach (var entry in journal)
            await Assert.ThrowsAsync<InvalidOperationException>(() => OwnerSession.AcquireAsync(store, stamp, root, entry));
        Assert.Equal(2, await observer.Set<OwnerEntry>().CountAsync());
    }

    private sealed class ObservedDisconnect : Exception;

    private static bool ConnectionLost(Exception error)
    {
        if (error is InvalidOperationException { InnerException: NpgsqlException cause }) error = cause;
        return error switch
        {
            PostgresException sql => sql.SqlState == PostgresErrorCodes.AdminShutdown,
            NpgsqlException transport => transport.GetBaseException() is EndOfStreamException
                or SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.Shutdown or SocketError.ConnectionAborted },
            _ => false
        };
    }

    private static async Task HoldAsync(Bootstrap store, string root, string stamp)
    {
        await using var owner = await OwnerSession.AcquireAsync(store, stamp, root);
        await owner.WriteAsync(async db =>
        {
            var thread = await RevisionLedger.CreateThreadAsync(db, Agent, false, default);
            var row = await InteractiveLedger.OrdinaryAsync(db, thread.Id, default);
            var run = new Run(owner.RunId, row.Id, "Owner", RunStatus.Created);
            var next = await InteractiveLedger.PrepareAsync(db, row, 0, run, null, null, default);
            Assert.NotNull(next);
            await InteractiveLedger.SaveStartAsync(db, row, next.Run, next.Inputs, next.Inputs[0].CreatedUtc, default);
            var now = DateTimeOffset.UtcNow;
            db.Messages.Add(Transcript.Write(new(row.Id, run.Id, 1, now, MessageRole.Assistant,
                [new ToolCallBlock("one", "probe", JsonElement.Parse("{}"))])));
            db.ToolInvocations.Add(new InvocationRow
            {
                RunId = run.Id,
                CallId = "one",
                Name = "probe",
                Arguments = "{}",
                RequestedUtc = now
            });
            var saved = await db.Runs.SingleAsync(r => r.Id == run.Id);
            saved.Revision = ++row.Revision;
            saved.ModelCalls = 1;
        });
        await DispatchAsync(owner, root);

        await Assert.ThrowsAsync<ObservedDisconnect>(() => owner.WriteAsync(async db =>
        {
            var thread = await db.Threads.SingleAsync(t => t.ActiveRunId == owner.RunId);
            await InteractiveLedger.PrepareEnqueueAsync(db, thread.Id, Agent, QueuedInputKind.FollowUp,
                "Rollback", null, new(), null, default);
            await db.SaveChangesAsync();
            await File.WriteAllTextAsync(Path.Join(root, "staged"), "ready");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!File.Exists(Path.Join(root, "disconnected"))) await Task.Delay(50, stop.Token);
            try { await db.Threads.CountAsync(stop.Token); }
            catch (Exception error) when (!stop.IsCancellationRequested && ConnectionLost(error))
            {
                throw new ObservedDisconnect();
            }
        }));
        Assert.True(owner.Stopped.IsCancellationRequested);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.WriteAsync(_ => throw new InvalidDataException()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchAsync(owner, root));
    }

    private static async Task DispatchAsync(OwnerSession owner, string root)
    {
        await owner.WriteAsync(async db =>
        {
            var pending = await db.ToolInvocations.SingleAsync(i => i.RunId == owner.RunId &&
                i.CallId == "one" && i.Status == InvocationStatus.Pending);
            pending.Status = InvocationStatus.Executing;
            pending.StartedUtc = DateTimeOffset.UtcNow;
            var run = await db.Runs.SingleAsync(r => r.Id == owner.RunId);
            var thread = await db.Threads.SingleAsync(t => t.ActiveRunId == run.Id);
            run.Revision = ++thread.Revision;
        });
        // One counted synthetic effect outside the database, after acknowledged admission.
        await File.AppendAllTextAsync(Path.Join(root, "effect"), "x", owner.Stopped);
    }
}
