using System.Data;
using AgentFletch.IntegrationTests;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AgentFletch.PostgreSqlTests;

internal static class OwnershipProbe
{
    internal static async Task<IDbContextTransaction> EnterAsync(ConversationModel db)
    {
        var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var row = await db.Database.SqlQueryRaw<int>("""SELECT "Id" AS "Value" FROM af."WriterBarrier" FOR UPDATE""").ToArrayAsync();
            if (row is not [1]) throw new InvalidDataException();
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    internal static Task ExerciseAsync(Bootstrap store, string stamp)
    {
        async Task<ConversationModel> Open() => await store.OpenAsync(stamp);
        async Task<bool> Prove(StampRow expected)
        {
            await using var db = await Open();
            await using var barrier = await EnterAsync(db);
            return await RelationalCheckpoint.ProveAsync(db, RelationalCheckpoint.Key(expected), TestContext.Current.CancellationToken);
        }

        return new CheckpointRace(Open, EnterAsync, Prove, ObserveWaitAsync).ExerciseAsync();
    }

    private static async Task ObserveWaitAsync(ConversationModel writer)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await writer.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS(SELECT FROM pg_locks
              WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(stop.Token))
            await Task.Delay(10, stop.Token);
    }
}
