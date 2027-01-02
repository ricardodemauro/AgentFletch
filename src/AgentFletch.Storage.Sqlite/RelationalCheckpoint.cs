using System.Collections.Immutable;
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

    // The caller holds the writer barrier and supplies the live or recovery ownership fence.
    internal static async Task TerminateAsync(ConversationModel db, ThreadRow thread, Guid root, Run terminal,
        long ordinal, ImmutableArray<AgentMessage> messages, Action<TaskRunRow> authorize, CancellationToken token)
    {
        if (thread.ActiveRunId != terminal.Id || terminal.ThreadId != thread.Id)
            throw new InvalidDataException("Inconsistent delegation data.");
        var owner = await db.Set<TaskRunRow>().SingleAsync(x => x.Run == terminal.Id && x.Root == root, token);
        authorize(owner);
        var run = await db.Runs.SingleAsync(x => x.Id == terminal.Id && x.Status == RunStatus.Running && x.Revision == thread.Revision, token);
        var calls = await db.ToolInvocations.Where(x => x.RunId == terminal.Id).OrderBy(x => x.Position).ToListAsync(token);
        Apply(db, run, calls, ordinal, terminal with { DeliveryId = null }, messages);
        thread.Revision = run.Revision = checked(thread.Revision + 1);
        run.EndedUtc = thread.UpdatedUtc;
        thread.ActiveRunId = null;
    }

    internal static void Apply(ConversationModel db, RunRow row, List<InvocationRow> calls, long ordinal,
        Run run, ImmutableArray<AgentMessage> messages)
    {
        if (run.DeliveryId != null || run.ContinuationOf != row.ContinuationOf || run.Input != row.Input || run.ModelCalls < row.ModelCalls || run.ToolCalls < row.ToolCalls ||
            !Enum.IsDefined(run.Status) || run.Status == RunStatus.Created ||
            (run.Failure is { } failure && (!Enum.IsDefined(failure) || run.Status != RunStatus.Failed)))
            throw new ArgumentException("Invalid run update.", nameof(run));

        var index = calls.TakeWhile(c => c.Result != null).Count();
        var ids = calls.Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message == null || message.ThreadId != row.ThreadId || message.RunId != row.Id ||
                message.Ordinal != ordinal++ || message.Role == MessageRole.User)
                throw new ArgumentException("Expected consecutive output for this run.", nameof(messages));
            if (message.Role == MessageRole.Assistant && index != calls.Count)
                throw new ArgumentException("Missing tool result.", nameof(messages));
            foreach (var call in message.Content.OfType<ToolCallBlock>())
            {
                if (!ids.Add(call.CallId))
                    throw new ArgumentException("Repeated call.", nameof(messages));
                var item = new InvocationRow
                {
                    RunId = run.Id,
                    CallId = call.CallId,
                    Name = call.Name,
                    Position = calls.Count,
                    Arguments = call.Arguments.GetRawText(),
                    RequestedUtc = message.CreatedUtc,
                    Status = InvocationStatus.Pending
                };
                calls.Add(item);
                db.ToolInvocations.Add(item);
            }
            foreach (var result in message.Content.OfType<ToolResultBlock>())
            {
                if (index == calls.Count || calls[index].CallId != result.CallId || calls[index].Name != result.Name)
                    throw new ArgumentException("Unexpected result.", nameof(messages));
                var item = calls[index++];
                item.Status = RelationalCheckpoint.Result(item.Status, result.IsError);
                item.Result = Transcript.EncodeResult(result);
                item.EndedUtc = message.CreatedUtc;
            }
            db.Messages.Add(Transcript.Write(message));
        }
        if (calls.Count != run.ToolCalls || (run.Status != RunStatus.Running && index != calls.Count))
            throw new ArgumentException("Invalid checkpoint.", nameof(run));
        row.ModelCalls = run.ModelCalls;
        row.ToolCalls = run.ToolCalls;
        row.Status = run.Status;
        row.Failure = run.Failure;
    }
}
