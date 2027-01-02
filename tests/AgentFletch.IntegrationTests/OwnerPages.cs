using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

internal static class OwnerPages
{
    private static Guid Key(int n) => new(n, 0, 0, new byte[8]);
    private static readonly DateTimeOffset Tie = DateTimeOffset.UnixEpoch.AddDays(1).AddTicks(-1);

    internal static async Task SeedAsync(ConversationModel db)
    {
        foreach (var (owner, schedule) in new[] { (1, 10), (1, 30), (2, 20) })
        {
            var id = Key(schedule);
            db.Threads.Add(new ThreadRow { Id = id, AgentId = "Same", CreatedUtc = Tie, UpdatedUtc = Tie });
            db.Add(new ScheduleRow
            {
                Id = id,
                Owner = Key(owner),
                ThreadId = id,
                Agent = "Same",
                Binding = "fixture",
                State = "Planning",
                Version = 3,
                Revision = 1,
                Cursor = Tie
            });
            db.Add(new ScheduleRevisionRow { Schedule = id, Number = 1, Effective = Tie, Definition = "{}" });
            for (int version = 1; version <= 3; version++)
            {
                var run = Key(schedule + version);
                var time = version == 3 ? Tie.AddTicks(1) : Tie;
                db.Runs.Add(new RunRow
                {
                    Id = run,
                    ThreadId = id,
                    Position = version,
                    Input = "fixture",
                    StartedUtc = time,
                    EndedUtc = time,
                    Status = RunStatus.Completed
                });
                db.Add(new OccurrenceRow
                {
                    Id = run,
                    Schedule = id,
                    Revision = 1,
                    Slot = $"manual/{version}",
                    State = "Admitted",
                    Resolved = time,
                    Adjustment = "None"
                });
                db.Add(new ScheduleChangeRow
                {
                    Schedule = id,
                    Revision = 1,
                    Version = version,
                    RunId = run,
                    AdmittedOccurrence = run,
                    Operation = run,
                    Digest = "fixture",
                    Recorded = time,
                    Receipt = "{}"
                });
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    internal static async Task RetireAsync(ConversationModel current, ConversationModel stale)
    {
        var old = await stale.Set<ScheduleRow>().SingleAsync(s => s.Id == Key(30));
        var row = await current.Set<ScheduleRow>().SingleAsync(s => s.Id == Key(30));
        row.Version++;
        row.State = "Archived";
        await current.SaveChangesAsync();
        old.Version++;
        old.State = "Paused";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
        Assert.Equal("Archived", (await current.Set<ScheduleRow>().AsNoTracking().SingleAsync(s => s.Id == Key(30))).State);
    }

    internal static async Task CheckAsync(Func<Guid, Guid?, Task<Guid[]>> page)
    {
        // SQLite can complete an async query synchronously. Start independent readers together.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Guid[]> Reader(int owner)
        {
            await gate.Task;
            return await page(Key(owner), null);
        }
        var readers = Task.WhenAll(Reader(1), Reader(2));
        gate.SetResult();
        var both = await readers;
        Assert.Equal(new[] { Key(33), Key(13) }, both[0]);
        Assert.Equal(new[] { Key(23), Key(22) }, both[1]);
        Assert.Empty(await page(Key(1), Key(22)));
        Assert.Empty(await page(Key(2), Key(13)));
        Assert.Empty(await page(Key(1), Key(999)));
        Assert.Equal(new[] { Key(32), Key(31) }, await page(Key(1), Key(13)));
        Assert.Equal(new[] { Key(12), Key(11) }, await page(Key(1), Key(31)));
        Assert.Empty(await page(Key(1), Key(11)));
    }
}
