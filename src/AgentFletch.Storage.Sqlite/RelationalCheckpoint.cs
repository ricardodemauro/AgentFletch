using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AgentFletch.Storage.Sqlite;

/// <summary>Immutable proof key. Contains no prompt, tool arguments or queue text.</summary>
public sealed record SqliteTaskWrite(Guid Operation, Guid Root, long ChangeSequence, long Version,
    string Kind, Guid? Run, long? Revision, string Digest);

internal static class RelationalCheckpoint
{
    internal static async Task<StampRow> MarkAsync<T>(ConversationModel db, Guid root, string kind, T change, CancellationToken token,
        Func<object, string> digest, Guid? run, long? revision)
    {
        var header = await db.Set<TaskRootRow>().SingleAsync(x => x.Root == root, token);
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
            Digest = digest(new { operation, root, kind, run, revision, header.Version, header.ChangeSequence, change })
        };
        db.Set<StampRow>().Add(stamp);
        return stamp;
    }

    internal static SqliteTaskWrite Key(StampRow stamp) => new(stamp.Operation, stamp.Root,
        stamp.ChangeSequence, stamp.Version, stamp.Kind, stamp.Run, stamp.Revision, stamp.Digest);

    // Caller holds the provider's writer barrier on a fresh context.
    internal static async ValueTask<bool> ProveAsync(ConversationModel db, SqliteTaskWrite write, CancellationToken token)
    {
        var actual = await db.Set<StampRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Operation == write.Operation, token);
        if (actual == null) return false;
        if (Key(actual) != write) throw new InvalidDataException("Inconsistent delegation data.");
        return true;
    }

    internal static async ValueTask CommitAsync(IDbContextTransaction tx, StampRow? stamp,
        Func<SqliteTaskWrite, ValueTask<bool>> prove, Func<SqliteTaskWrite, bool?, Exception> lost)
    {
        try { tx.Commit(); }
        catch when (stamp != null)
        {
            var write = Key(stamp);
            bool? committed = null;
            try
            {
                tx.Dispose();
                committed = await prove(write);
            }
            catch
            {
                // No authoritative answer. Preserve the exact key for later inspection.
            }
            // Return the originally computed queue/paired result only on exact proof.
            // Dispatch requires the original acknowledgement even with a matching stamp.
            if (committed != true || write.Kind == "Executing")
                throw lost(write, committed);
        }
    }

    internal static void RequireOwner(TaskRunRow owner, Guid nonce, bool leased)
    {
        if (!leased || nonce != owner.OwnerNonce)
            throw new InvalidOperationException("Unowned task run.");
    }

    internal static void Begin(List<InvocationRow> calls, string callId, bool stopRequested, Func<Exception> stopped)
    {
        var next = calls.FirstOrDefault(c => c.Result is null);
        if (next == null || next.Status != InvocationStatus.Pending || next.CallId != callId)
            throw new InvalidOperationException("Expected the next pending call.");
        if (stopRequested)
            throw stopped();
        next.StartedUtc = DateTimeOffset.UtcNow;
        next.Status = InvocationStatus.Executing;
    }

    internal static InvocationStatus Result(InvocationStatus status, bool error) => (status, error) switch
    {
        (InvocationStatus.Pending, true) => InvocationStatus.Rejected,
        (InvocationStatus.Executing, false) => InvocationStatus.Succeeded,
        (InvocationStatus.Executing, true) => InvocationStatus.Uncertain,
        _ => throw new ArgumentException("Tool did not execute.", "messages")
    };
}
