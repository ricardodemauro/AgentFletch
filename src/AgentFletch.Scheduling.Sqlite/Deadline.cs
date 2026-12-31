using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

internal enum WakeStatus { Running, TimeoutPending, TimedOut, Completed, Cancelled, Failed, RecoveryRequired, EffectHold }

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
    internal async Task<WakeStatus> StatusAsync(ScheduleAddress address, Guid occurrence,
        TimeProvider clock, CancellationToken token)
    {
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        var root = await Owned(db, address, token);
        var change = await db.ScheduleChanges.SingleAsync(c => c.Schedule == root.Id &&
            c.AdmittedOccurrence == occurrence, token);
        var receipt = Receipt(change);
        var run = await db.Runs.SingleAsync(r => r.ThreadId == root.ThreadId && r.Id == change.RunId, token);
        if (receipt.RunId != run.Id) throw new InvalidDataException();
        if (run.Status == RunStatus.Running)
        {
            if (await db.ScheduleTimeouts.AnyAsync(t => t.RunId == run.Id, token))
                return WakeStatus.TimeoutPending;
            var now = clock.GetUtcNow();
            return now >= receipt.Recorded && now < receipt.EffectiveDeadline
                ? WakeStatus.Running : WakeStatus.RecoveryRequired;
        }
        if (await db.ToolInvocations.AnyAsync(i => i.RunId == run.Id &&
            i.Status != InvocationStatus.Succeeded && i.Status != InvocationStatus.Rejected, token))
            return WakeStatus.EffectHold;
        return run.Status switch
        {
            RunStatus.Failed when run.Failure == RunFailure.Timeout => WakeStatus.TimedOut,
            RunStatus.Failed => WakeStatus.Failed,
            RunStatus.Completed => WakeStatus.Completed,
            RunStatus.Cancelled => WakeStatus.Cancelled,
            _ => WakeStatus.RecoveryRequired
        };
    }
}
