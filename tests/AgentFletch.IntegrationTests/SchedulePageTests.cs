using AgentFletch.Scheduling.Sqlite;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    [Fact]
    public async Task ConcurrentHistoryQueriesRejectForeignCursorsAndKeepArchivedRuns()
    {
        var store = await Open();
        await using (var db = store.OpenContext())
        {
            await OwnerPages.SeedAsync(db);
            await using var stale = store.OpenContext();
            await OwnerPages.RetireAsync(db, stale);
        }
        var ledger = new SqliteScheduleLedger(await Open());
        await OwnerPages.CheckAsync(async (owner, before) =>
            (await ledger.RunsAsync(owner, null, null, null, null, before, 2, Token)).Select(r => r.Run).ToArray());
    }
}
