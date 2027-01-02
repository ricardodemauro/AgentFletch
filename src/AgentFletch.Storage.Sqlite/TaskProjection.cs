using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    public async ValueTask<TaskState> ReadTasksAsync(Guid rootThreadId, CancellationToken token = default)
    {
        var view = await ReadViewAsync(rootThreadId, token);
        return view.Image.Read(view.Threads[rootThreadId]);
    }

    async ValueTask<long> IPersistentTaskStore.SequenceAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.TaskRoots.Where(x => x.Root == root).Select(x => x.ChangeSequence).SingleAsync(token);
    }

    ValueTask<TaskView> IPersistentTaskStore.ReadViewAsync(Guid root, CancellationToken token) =>
        ReadViewAsync(root, token);

    async ValueTask<bool> IPersistentTaskStore.ForeignAsync(Guid root, Guid id, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.Tasks.AnyAsync(x => x.Task == id && x.Root != root, token) ||
            await db.Deliveries.AnyAsync(x => x.Delivery == id && x.Root != root, token);
    }

    async ValueTask<ImmutableHashSet<Guid>> IPersistentTaskStore.StoppedAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        var ids = await (from task in db.TaskRuns
                         join thread in db.Threads on task.Thread equals thread.Id
                         where task.Root == root && task.StopRequested && thread.ActiveRunId == task.Run
                         select task.Run).ToListAsync(token);
        return [.. ids];
    }

    private static void Require(bool valid) => LedgerView.Require(valid);

    private async ValueTask<TaskView> ReadViewAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await db.Database.OpenConnectionAsync(token);
        using var read = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        db.Database.UseTransaction(read);
        return await LedgerView.ReadAsync(db, root, read.Commit, token);
    }
}
