using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WakeStatus>))]
public enum WakeStatus { Running, TimeoutPending, TimedOut, Completed, Cancelled, Failed, RecoveryRequired }
public sealed record RunEvidence(Guid Thread, Guid Occurrence, Guid Run, long Revision,
    DateTimeOffset Admitted, DateTimeOffset? Deadline, DateTimeOffset? EffectiveDeadline, WakeStatus Status,
    bool ToolPending, bool EffectHold, int ModelCalls, int ToolCalls);

public sealed partial class SqliteScheduleLedger
{
    private sealed class WakeBudget(TimeProvider clock, int minutes, TimeSpan agentLimit)
    {
        private long _start;
        public TimeSpan Limit { get; } = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(minutes).Ticks, agentLimit.Ticks));
        public Task Alarm { get; private set; } = null!;

        public DateTimeOffset Start(CancellationToken done)
        {
            _start = clock.GetTimestamp();
            var now = clock.GetUtcNow();
            Alarm = Task.Delay(Limit, clock, done);
            return now;
        }

        // A delayed timer callback cannot authorize another operation.
        public bool Expired() => Alarm.IsCompletedSuccessfully || clock.GetElapsedTime(_start) >= Limit;
    }

    private async Task ObserveTimeoutAsync(Guid run, WakeBudget budget, CancellationTokenSource stop)
    {
        try { await budget.Alarm.ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        // Signal without waiting for uncooperative callbacks. This marker
        // never updates the run, releases ownership or supersedes settlement.
        var signal = stop.CancelAsync();
        try
        {
            using var db = store.OpenContext();
            using var tx = await db.Database.BeginTransactionAsync();
            if (await db.Runs.AnyAsync(r => r.Id == run && r.Status == RunStatus.Running))
            {
                db.ScheduleTimeouts.Add(new ScheduleTimeoutRow { RunId = run });
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
        }
        finally { await signal; }
    }

    // Observation cannot start, resume, recover or cancel work. An overdue
    // running row without a signal may reflect a crash or clock change.
    public async Task<RunEvidence> ReadRunAsync(ScheduleAddress address, Guid runId,
        TimeProvider clock, CancellationToken token = default)
    {
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        var root = await Owned(db, address, token);
        var change = await db.ScheduleChanges.SingleOrDefaultAsync(c => c.Schedule == root.Id &&
            c.RunId == runId && c.AdmittedOccurrence != null, token) ?? throw new KeyNotFoundException();
        var receipt = Receipt(change);
        var run = await db.Runs.SingleAsync(r => r.ThreadId == root.ThreadId && r.Id == runId, token);
        if (receipt.RunId != run.Id || receipt.Changes.Single().Id != change.AdmittedOccurrence)
            throw new InvalidDataException();
        var running = run.Status == RunStatus.Running;
        var pending = running && await db.ScheduleTimeouts.AnyAsync(t => t.RunId == run.Id, token);
        var executing = await db.ToolInvocations.AnyAsync(i => i.RunId == run.Id &&
            i.Status == InvocationStatus.Executing, token);
        var hold = await db.ToolInvocations.AnyAsync(i => i.RunId == run.Id &&
            (i.Status == InvocationStatus.Uncertain || !running &&
             (i.Status == InvocationStatus.Pending || i.Status == InvocationStatus.Executing)), token);
        var now = clock.GetUtcNow();
        var status = run.Status switch
        {
            RunStatus.Running when pending => WakeStatus.TimeoutPending,
            RunStatus.Running when now >= receipt.Recorded && now < receipt.EffectiveDeadline => WakeStatus.Running,
            RunStatus.Failed when run.Failure == RunFailure.Timeout => WakeStatus.TimedOut,
            RunStatus.Failed => WakeStatus.Failed,
            RunStatus.Completed => WakeStatus.Completed,
            RunStatus.Cancelled => WakeStatus.Cancelled,
            _ => WakeStatus.RecoveryRequired
        };
        return new(root.ThreadId, change.AdmittedOccurrence.Value, run.Id, change.Revision, receipt.Recorded,
            receipt.Deadline, receipt.EffectiveDeadline, status, running && executing, hold, run.ModelCalls, run.ToolCalls);
    }
}
