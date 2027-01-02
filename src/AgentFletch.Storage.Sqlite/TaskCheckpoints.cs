using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

/// <summary>Settlement requires inspection. A committed Executing marker never permits redispatch.</summary>
public sealed class SqliteTaskWriteException : IOException, ITaskWriteFailure
{
    public SqliteTaskWrite Write { get; }
    public bool? Committed { get; }
    private readonly TaskWriteProof? _proof;
    TaskWriteProof? ITaskWriteFailure.Unresolved => _proof;

    internal SqliteTaskWriteException(SqliteTaskWrite write, bool? committed, SqliteAgentStore store)
        : base("Task write acknowledgement lost. Inspect the operation before recovery.")
    {
        Write = write;
        Committed = committed;
        if (committed == null)
            _proof = new(write.Operation, token => store.ProveTaskWriteAsync(write, token));
    }
}

public sealed partial class SqliteAgentStore
{
    private static async Task<StampRow?> MarkQueueAsync<T>(ConversationDb db, AgentThread before, string kind, T change, CancellationToken token)
    {
        var thread = before.Id;
        var member = await db.TaskMembers.SingleOrDefaultAsync(x => x.Thread == thread, token);
        if (member == null)
            return null;
        if (member.Root != thread)
            throw new InvalidOperationException("No child input.");
        return await MarkAsync(db, thread, kind, new { before, change }, token, before.ActiveRunId, before.Revision);
    }

    private static Task<StampRow> MarkAsync<T>(ConversationDb db, Guid root, string kind, T change, CancellationToken token,
        Guid? run = null, long? revision = null) =>
        RelationalCheckpoint.MarkAsync(db, root, kind, change, token, TaskEvidence.Digest, run, revision);

    private static SqliteTaskWrite Key(StampRow stamp) => RelationalCheckpoint.Key(stamp);

    /// <summary>Resolve an ambiguous task write using a fresh SQLite writer barrier.</summary>
    public async ValueTask<bool> ProveTaskWriteAsync(SqliteTaskWrite write, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var db = new ConversationDb(_options);
        using var barrier = await db.Database.BeginTransactionAsync(token);
        return await RelationalCheckpoint.ProveAsync(db, write, token);
    }

    private ValueTask CommitCheckpointAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx,
        StampRow? stamp) => RelationalCheckpoint.CommitAsync(tx, stamp,
            write => ProveTaskWriteAsync(write),
            (write, committed) => new SqliteTaskWriteException(write, committed, this));
}
