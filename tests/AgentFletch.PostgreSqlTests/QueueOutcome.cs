using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

// The test coordinator holds the referenced row until this process is stopped inside COMMIT.
internal static class QueueOutcome
{
    private const string Agent = "CommitProbe";
    private static readonly Guid RunId = new("5fe88a14-bca1-4994-9df1-6d410281feb9");
    private static readonly QueuedInput Item = new(0, QueuedInputKind.FollowUp, "Keep\0me 🌐", "confirmed");

    internal static async Task CheckAsync(Bootstrap store, string stamp, string mode)
    {
        await using var db = await store.OpenAsync(stamp);
        await using var tx = await OwnershipProbe.EnterAsync(db);
        if (mode == "prepare")
        {
            var thread = await RevisionLedger.CreateThreadAsync(db, Agent, false, default);
            var row = await InteractiveLedger.OrdinaryAsync(db, thread.Id, default);
            var run = new Run(RunId, row.Id, "Commit fixture", RunStatus.Created);
            var start = await InteractiveLedger.PrepareAsync(db, row, 0, run, null, null, default);
            Assert.NotNull(start);
            await InteractiveLedger.SaveStartAsync(db, row, start.Run, start.Inputs, start.Inputs[0].CreatedUtc, default);
            await tx.CommitAsync();
            return;
        }

        // New statement after the writer barrier. The active run pins the exact thread.
        var saved = await db.Runs.SingleAsync(r => r.Id == RunId);
        var active = await InteractiveLedger.OrdinaryAsync(db, saved.ThreadId, default);
        Assert.Equal(Agent, active.AgentId);
        Assert.Equal(RunId, active.ActiveRunId);
        Assert.Equal(1, active.Revision);
        Assert.Equal(active.Revision, saved.Revision);
        Assert.Equal(RunStatus.Running, saved.Status);
        var message = Transcript.Read(await db.Messages.SingleAsync(m => m.ThreadId == active.Id));
        Assert.Equal(RunId, message.RunId);
        Assert.Equal(MessageRole.User, message.Role);
        Assert.Equal("Commit fixture", Assert.IsType<TextBlock>(Assert.Single(message.Content)).Text);
        Assert.False(await db.ToolInvocations.AnyAsync(i => i.RunId == RunId));

        var queue = await db.QueuedInputs.Where(i => i.ThreadId == active.Id).ToListAsync();
        if (mode == "proof")
        {
            var item = Assert.Single(queue);
            Assert.Equal("Pending", item.State);
            Assert.Equal(Item, item.Snapshot());
            return;
        }
        Assert.Empty(queue);
        if (mode == "absent") return;

        var commit = mode == "confirm";
        await InteractiveLedger.PrepareEnqueueAsync(db, active.Id, Agent, Item.Kind,
            commit ? Item.Text : "must roll back", commit ? Item.CommandId : "rejected",
            new(), new QueueCondition(active.Snapshot(), []), default);
        await db.SaveChangesAsync();
        // Auxiliary tables exist only in the disposable cluster, outside the stamped application schema.
        await db.Database.ExecuteSqlRawAsync("SET LOCAL application_name = 'af_commit_child'");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO coordination.waiter VALUES ({(commit ? 2 : 1)})");
        await tx.CommitAsync();
        Assert.Fail("The writer must not process a commit response.");
    }
}
