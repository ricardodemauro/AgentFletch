using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

// Use only inside the store's writer transaction. Lease acquisition, task stamps
// and commit remain with the caller. Preparing a queue change does not save it.
internal static class InteractiveLedger
{
    private static async Task<ThreadRow> InteractiveAsync(ConversationModel db, Guid threadId, CancellationToken token)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Writer transaction required.");
        if (await db.Set<ScheduleRow>().AnyAsync(s => s.ThreadId == threadId, token))
            throw new InvalidOperationException("Dedicated schedule root.");
        return await db.Threads.SingleOrDefaultAsync(t => t.Id == threadId, token) ?? throw new KeyNotFoundException();
    }

    internal static async Task<ThreadRow> OrdinaryAsync(ConversationModel db, Guid threadId, CancellationToken token)
    {
        var thread = await InteractiveAsync(db, threadId, token);
        if (await db.Set<MemberRow>().AnyAsync(m => m.Thread == threadId, token))
            throw new InvalidOperationException("Delegation admission required.");
        return thread;
    }

    internal static void CheckIdle(ThreadRow thread, long expectedRevision)
    {
        if (thread.Revision != expectedRevision || thread.ActiveRunId != null)
            throw new InvalidOperationException("Stale revision or busy thread.");
    }

    internal sealed record Admission(Run Run, ImmutableArray<AgentMessage> Inputs, ImmutableArray<QueuedInput> Remaining);

    internal static async Task<Admission?> PrepareAsync(ConversationModel db, ThreadRow thread, long expectedRevision,
        Run? run, QueueModes? modes, RunLimits? limits, CancellationToken cancellationToken)
    {
        var threadId = thread.Id;
        if (thread.RootId != null && await db.Handoffs.AnyAsync(h =>
            h.ThreadId == threadId && !db.Runs.Any(r => r.ContinuationOf == h.RunId), cancellationToken))
            throw new InvalidOperationException("Reserved continuation.");
        CheckIdle(thread, expectedRevision);
        var ordinal = await NextOrdinalAsync(db, thread.Id, cancellationToken);
        ImmutableArray<AgentMessage> inputs;
        ImmutableArray<QueuedInput> remaining = [];
        if (run == null)
        {
            var batch = Claim(db, threadId, modes!, false, limits!, out remaining);
            if (batch.IsEmpty)
                return null;
            run = new(Guid.NewGuid(), threadId, batch[0].Text, RunStatus.Running);
            inputs = InputQueue.Messages(batch, run, ordinal);
        }
        else
        {
            if (await Pending(db, threadId).AnyAsync(cancellationToken) ||
                await db.Runs.AnyAsync(r => r.Id == run.Id, cancellationToken))
                throw new InvalidOperationException("Pending inputs or reused run ID.");
            run = run with { Status = RunStatus.Running };
            inputs = [new(thread.Id, run.Id, ordinal, DateTimeOffset.UtcNow,
                MessageRole.User, [new TextBlock(run.Input)])];
        }
        return new(run, inputs, remaining);
    }

    internal static async Task SaveStartAsync(ConversationModel db, ThreadRow thread, Run run,
        ImmutableArray<AgentMessage> inputs, DateTimeOffset started, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction == null || run.ThreadId != thread.Id)
            throw new InvalidOperationException("Expected a matching run and writer transaction.");
        var threadId = thread.Id;
        await RevisionLedger.RequireCurrentAsync(db, thread.AgentId, cancellationToken);
        thread.ActiveRunId = run.Id;
        thread.Revision = checked(thread.Revision + 1);
        thread.UpdatedUtc = started;
        db.Runs.Add(new RunRow
        {
            Id = run.Id,
            ThreadId = thread.Id,
            Position = checked((await db.Runs.Where(r => r.ThreadId == threadId)
                .MaxAsync(r => (long?)r.Position, cancellationToken) ?? -1) + 1),
            ContinuationOf = run.ContinuationOf,
            Input = run.Input,
            Status = RunStatus.Running,
            Revision = thread.Revision,
            StartedUtc = thread.UpdatedUtc
        });
        db.Messages.AddRange(inputs.Select(Transcript.Write));
        await db.SaveChangesAsync(cancellationToken);
    }

    internal static Task<long> NextOrdinalAsync(ConversationModel db, Guid threadId, CancellationToken token) =>
        db.Messages.LongCountAsync(m => m.ThreadId == threadId, token);

    internal static IOrderedQueryable<InputRow> Pending(ConversationModel db, Guid threadId) =>
        db.QueuedInputs.Where(i => i.ThreadId == threadId && i.State == "Pending").OrderBy(i => i.Position);

    internal static ImmutableArray<QueuedInput> Claim(ConversationModel db, Guid threadId, QueueModes modes,
        bool steeringOnly, RunLimits limits, out ImmutableArray<QueuedInput> remaining)
    {
        var rows = Pending(db, threadId).ToList();
        var batch = InputQueue.Select([.. rows.Select(i => i.Snapshot())], modes, steeringOnly, limits);
        var positions = batch.Select(i => i.Position).ToHashSet();
        foreach (var row in rows.Where(i => positions.Contains(i.Position)))
            row.State = "Claimed";
        remaining = [.. rows.Where(i => i.State == "Pending").Select(i => i.Snapshot())];
        return batch;
    }

    internal static async Task<(AgentThread Thread, ImmutableArray<QueuedInput> Snapshot, QueuedInput Item)> PrepareEnqueueAsync(
        ConversationModel db, Guid threadId, string agentId, QueuedInputKind kind, string text,
        string? commandId, RunLimits limits, QueueCondition? condition, CancellationToken token)
    {
        var thread = await InteractiveAsync(db, threadId, token);
        await RevisionLedger.RequireCurrentAsync(db, thread.AgentId, token);
        if (thread.AgentId != agentId || thread.ActiveRunId == null)
            throw new InvalidOperationException("Expected an active thread for this agent.");
        var last = await db.QueuedInputs.Where(i => i.ThreadId == threadId).MaxAsync(i => (long?)i.Position, token);
        var item = new QueuedInput(checked((last ?? -1) + 1), kind, text, commandId);
        var pending = await Pending(db, threadId).ToListAsync(token);
        ImmutableArray<QueuedInput> snapshot = [.. pending.Select(i => i.Snapshot())];
        condition?.Check(thread.Snapshot(), snapshot);
        InputQueue.CheckAppend(snapshot, item, limits);
        db.QueuedInputs.Add(new InputRow
        {
            ThreadId = threadId,
            Position = item.Position,
            Kind = kind,
            Text = text,
            CommandId = commandId,
            State = "Pending"
        });
        return (thread.Snapshot(), snapshot, item);
    }

    internal static async Task<(AgentThread Thread, ImmutableArray<QueuedInput> Snapshot)> PrepareClearAsync(
        ConversationModel db, Guid threadId, QueueCondition? condition, CancellationToken token)
    {
        var thread = await InteractiveAsync(db, threadId, token);
        var rows = await Pending(db, threadId).ToListAsync(token);
        ImmutableArray<QueuedInput> snapshot = [.. rows.Select(i => i.Snapshot())];
        condition?.Check(thread.Snapshot(), snapshot);
        foreach (var row in rows)
            row.State = "Cleared";
        return (thread.Snapshot(), snapshot);
    }
}
