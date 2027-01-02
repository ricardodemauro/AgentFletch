using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

internal static class RevisionRace
{
    internal static async Task ExerciseAsync(Bootstrap store, string stamp)
    {
        await using var writer = await store.OpenAsync(stamp);
        var first = await RevisionLedger.CreateAsync(writer, "Reader", "Review", "local",
            new AgentReadScope("guide", ["read_file"], []), default);

        // Wait on a different physical connection, then evaluate the binding in a new statement.
        async Task AdmitAsync(string binding)
        {
            await using var reader = await store.OpenAsync(stamp);
            await using var tx = await OwnershipProbe.EnterAsync(reader);
            await RevisionLedger.CreateThreadAsync(reader, binding, false, default);
            await tx.CommitAsync();
        }

        async Task EditAsync()
        {
            await using var competitor = await store.OpenAsync(stamp);
            await using var tx = await OwnershipProbe.EnterAsync(competitor);
            await RevisionLedger.AppendAsync(competitor, first.Id, first.Binding, "Lost", "", false, null, default);
            await tx.CommitAsync();
        }

        await using (var tx = await OwnershipProbe.EnterAsync(writer))
        {
            await RevisionLedger.AppendAsync(writer, first.Id, first.Binding, "", "", true, null, default);
            var accepted = AdmitAsync(first.Binding);
            await OwnershipProbe.ObserveWaitAsync(writer);
            await tx.RollbackAsync();
            await accepted;
        }
        writer.ChangeTracker.Clear();

        AgentRevision second;
        await using (var tx = await OwnershipProbe.EnterAsync(writer))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RevisionLedger.AppendAsync(writer, first.Id, first.Binding, "Reader", "", false, null, default, "other"));
            second = await RevisionLedger.AppendAsync(writer, first.Id, first.Binding, "Reader", "Updated 🌐", false, null, default);
            var stale = EditAsync();
            await OwnershipProbe.ObserveWaitAsync(writer);
            await tx.CommitAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdmitAsync(first.Binding));
        await AdmitAsync(second.Binding);
        await using (var tx = await OwnershipProbe.EnterAsync(writer))
        {
            await RevisionLedger.AppendAsync(writer, second.Id, second.Binding, "", "", true, null, default);
            var stale = AdmitAsync(second.Binding);
            await OwnershipProbe.ObserveWaitAsync(writer);
            await tx.CommitAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale);
        }
    }

    internal static async Task ReopenAsync(Probe db)
    {
        var rows = await db.AgentRevisions.AsNoTracking().OrderBy(r => r.Revision).ToArrayAsync();
        Assert.Equal([1L, 2L, 3L], rows.Select(r => r.Revision));
        Assert.All(rows, row => Assert.Equal(rows[0].Id, row.Id));
        Assert.Equal("guide", rows[0].ReadScope!.Alias);
        Assert.Equal(["read_file"], rows[0].ReadScope!.Readers);
        Assert.Null(rows[1].ReadScope);
        Assert.Equal("Updated 🌐", rows[1].Instructions);
        Assert.True(rows[2].Archived);
        Assert.Equal(rows[1].Instructions, rows[2].Instructions);
        await using var tx = await OwnershipProbe.EnterAsync(db);
        foreach (var row in rows)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RevisionLedger.CreateThreadAsync(db, row.Binding, false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RevisionLedger.AppendAsync(db, rows[2].Id, rows[2].Binding, "Revived", "", false, null, default));
        var threads = await db.Threads.Where(t => t.AgentId.StartsWith(AgentRevision.Prefix)).ToListAsync();
        Assert.Equal(2, threads.Count);
        Assert.Single(threads, t => t.AgentId == rows[0].Binding);
        Assert.Single(threads, t => t.AgentId == rows[1].Binding);
        Assert.All(threads, t => Assert.Null(t.ActiveRunId));
        Assert.False(await db.Database.SqlQueryRaw<bool>("""
            SELECT has_table_privilege(current_user, 'af."AgentRevisions"', 'UPDATE,DELETE,TRUNCATE') AS "Value"
            """).SingleAsync());
    }
}
