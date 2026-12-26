using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

/// <summary>Immutable proof key. Contains no prompt, tool arguments or queue text.</summary>
public sealed record SqliteTaskWrite(Guid Operation, Guid Root, long ChangeSequence, long Version,
    string Kind, Guid? Run, long? Revision, string Digest);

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

    private static async Task<StampRow> MarkAsync<T>(ConversationDb db, Guid root, string kind, T change, CancellationToken token,
        Guid? run = null, long? revision = null)
    {
        var header = await db.TaskRoots.SingleAsync(x => x.Root == root, token);
        var operation = Guid.NewGuid();
        header.ChangeSequence = checked(header.ChangeSequence + 1);
        var stamp = new StampRow
        {
            Operation = operation,
            Root = root,
            Kind = kind,
            Run = run,
            Revision = revision,
            Version = header.Version,
            ChangeSequence = header.ChangeSequence,
            Digest = TaskEvidence.Digest(new { operation, root, kind, run, revision, header.Version, header.ChangeSequence, change })
        };
        db.TaskCommits.Add(stamp);
        return stamp;
    }

    private static SqliteTaskWrite Key(StampRow stamp) => new(stamp.Operation, stamp.Root,
        stamp.ChangeSequence, stamp.Version, stamp.Kind, stamp.Run, stamp.Revision, stamp.Digest);

    /// <summary>Resolve an ambiguous task write using a fresh SQLite writer barrier.</summary>
    public async ValueTask<bool> ProveTaskWriteAsync(SqliteTaskWrite write, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var db = new ConversationDb(_options);
        using var barrier = await db.Database.BeginTransactionAsync(token);
        var actual = await db.TaskCommits.FindAsync([write.Operation], token);
        if (actual == null)
            return false;
        Require(Key(actual) == write);
        return true;
    }

    private async ValueTask CommitCheckpointAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx,
        StampRow? stamp)
    {
        try { tx.Commit(); }
        catch when (stamp != null)
        {
            var write = Key(stamp);
            bool? committed = null;
            try
            {
                tx.Dispose();
                committed = await ProveTaskWriteAsync(write);
            }
            catch
            {
                // No authoritative answer. Preserve the exact key for later inspection.
            }
            // Return the originally computed queue/paired result only on exact proof.
            // Dispatch requires the original acknowledgement even with a matching stamp.
            if (committed != true || write.Kind == "Executing")
                throw new SqliteTaskWriteException(write, committed, this);
        }
    }
}
