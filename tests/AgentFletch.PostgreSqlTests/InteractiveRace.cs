using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

internal static class InteractiveRace
{
    private const string Agent = "QueueProbe";
    private const string First = "First 🌐";
    private const string Deferred = "Next\0step";

    internal static async Task SeedAsync(Bootstrap store, string stamp)
    {
        await using var db = await store.OpenAsync(stamp);
        await using var tx = await OwnershipProbe.EnterAsync(db);
        var retired = await db.Threads.AsNoTracking().FirstAsync(t => t.AgentId.StartsWith(AgentRevision.Prefix));
        var stale = await InteractiveLedger.OrdinaryAsync(db, retired.Id, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(db, stale));
        var dedicated = await db.Schedules.Select(s => s.ThreadId).FirstAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => InteractiveLedger.OrdinaryAsync(db, dedicated, default));
        await RevisionLedger.CreateThreadAsync(db, Agent, false, default);
        await tx.CommitAsync();
    }

    private static async Task StartAsync(Probe db, ThreadRow row)
    {
        var run = new Run(Guid.NewGuid(), row.Id, First, RunStatus.Created);
        var next = await InteractiveLedger.PrepareAsync(db, row, 0, run, null, null, default);
        Assert.NotNull(next);
        await InteractiveLedger.SaveStartAsync(db, row, next.Run, next.Inputs, next.Inputs[0].CreatedUtc, default);
    }

    internal static async Task CompeteAsync(Bootstrap store, string stamp)
    {
        await using var db = await store.OpenAsync(stamp);
        // The winner waits for the other process to reach the barrier before it inserts.
        var observed = (await db.Threads.AsNoTracking().SingleAsync(t => t.AgentId == Agent)).Snapshot();
        Assert.Null(observed.ActiveRunId);
        await using var tx = await OwnershipProbe.EnterAsync(db);
        var row = await InteractiveLedger.OrdinaryAsync(db, observed.Id, default);
        if (row.ActiveRunId == null)
        {
            await OwnershipProbe.ObserveWaitAsync(db);
            await StartAsync(db, row);
            var empty = new QueueCondition(row.Snapshot(), []);
            await InteractiveLedger.PrepareEnqueueAsync(db, row.Id, Agent, QueuedInputKind.FollowUp,
                Deferred, "first", new(), empty, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(db, row));
        var prior = new QueueCondition(row.Snapshot(), []);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InteractiveLedger.PrepareEnqueueAsync(db, row.Id, Agent, QueuedInputKind.FollowUp,
                "Lost", null, new(), prior, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InteractiveLedger.PrepareClearAsync(db, row.Id, prior, default));
        var expected = new QueuedInput(0, QueuedInputKind.FollowUp, Deferred, "first");
        var current = new QueueCondition(row.Snapshot(), [expected]);
        await InteractiveLedger.PrepareClearAsync(db, row.Id, current, default);
        await db.SaveChangesAsync();
        var (_, _, item) = await InteractiveLedger.PrepareEnqueueAsync(db, row.Id, Agent,
            QueuedInputKind.Steering, Deferred, "second", new(), prior, default);
        Assert.Equal(1, item.Position);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal static async Task ReopenAsync(Probe db)
    {
        await using var tx = await OwnershipProbe.EnterAsync(db);
        var row = await db.Threads.SingleAsync(t => t.AgentId == Agent);
        Assert.Equal(1, row.Revision);
        var run = await db.Runs.SingleAsync(r => r.ThreadId == row.Id);
        Assert.Equal(row.ActiveRunId, run.Id);
        Assert.Equal(RunStatus.Running, run.Status);
        var message = Transcript.Read(await db.Messages.SingleAsync(m => m.ThreadId == row.Id));
        Assert.Equal(run.Id, message.RunId);
        Assert.Equal(First, Assert.IsType<TextBlock>(Assert.Single(message.Content)).Text);
        var items = await db.QueuedInputs.Where(i => i.ThreadId == row.Id).OrderBy(i => i.Position).ToListAsync();
        Assert.Equal(["Cleared", "Pending"], items.Select(i => i.State));
        Assert.Equal(new QueuedInput(1, QueuedInputKind.Steering, Deferred, "second"), items[1].Snapshot());
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(db, row));
        var batch = InteractiveLedger.Claim(db, row.Id, new(), true, new(), out var remaining);
        Assert.Equal(items[1].Snapshot(), Assert.Single(batch));
        Assert.Empty(remaining);
        await db.SaveChangesAsync();
        await tx.RollbackAsync();
        Assert.Equal(1, await InteractiveLedger.Pending(db, row.Id).CountAsync());
    }
}
