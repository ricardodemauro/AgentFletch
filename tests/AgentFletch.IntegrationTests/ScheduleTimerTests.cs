using System.Data.Common;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Scheduling.Timers;
using Microsoft.Data.Sqlite;
using Quartz;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private sealed class TimerClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task PersistedPulseAdvancesOnceAndStaleCallbacksCannotUndoPause()
    {
        if (!OperatingSystem.IsLinux()) return;
        var ledger = new SqliteScheduleLedger(await Open());
        var plan = await Plan(ledger, Daily);
        var clock = new TimerClock();
        var first = new Projection(ledger, [_address], clock);
        var key = Projection.Key(plan);
        var job = new JobKey(_address.Schedule.ToString("N"));
        await using (var store = await TimerStore.OpenAsync(_folder.FullName, true, first, clock, Token))
        {
            var trigger = await store.Scheduler.GetTrigger(key, Token);
            Assert.Equal(plan.Next!.Resolved, trigger!.NextFireTimeUtc);
            Assert.Empty(trigger.JobDataMap);
            Assert.Empty((await store.Scheduler.GetJobDetail(job, Token))!.JobDataMap);
            // Quartz consumed the one-shot before the wall clock moved back.
            Assert.True(await store.Scheduler.UnscheduleJob(key, Token));
            await first.SignalAsync(job, key, Token);
            Assert.Equal(plan.Next.Resolved, (await store.Scheduler.GetTrigger(key, Token))?.NextFireTimeUtc);
            Assert.Null((await ledger.ReadAsync(_address, Token)).Waiting);
        }

        var next = new Projection(ledger, [_address], clock);
        await using var reopened = await TimerStore.OpenAsync(_folder.FullName, false, next, clock, Token);
        await Apply(ledger, plan.Version, new ManualWake(), Start);
        clock.Now = plan.Next!.Resolved;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        await reopened.Scheduler.Start(limit.Token);
        ScheduleSnapshot after;
        do
        {
            await Task.Delay(20, limit.Token);
            after = await ledger.ReadAsync(_address, limit.Token);
        } while (after.Waiting == null);
        Assert.Equal(plan.Next.Id, after.Waiting.Id);
        await next.SignalAsync(job, key, Token);
        Assert.NotNull(await reopened.Scheduler.GetTrigger(Projection.Key(after), Token));
        var paused = await Apply(ledger, after.Version, new PausePlanning(), clock.Now);
        clock.Now = after.Next!.Resolved;
        await next.SignalAsync(job, Projection.Key(after), Token);
        await next.ReconcileAsync(_address, false, Token);
        Assert.Empty(await reopened.Scheduler.GetTriggersOfJob(job, Token));
        Assert.Equal(paused.Version, (await ledger.ReadAsync(_address, Token)).Version);
        Assert.Empty((await (await Open()).ReadAsync(plan.Root.ThreadId, Token)).Runs);
    }

    [Fact]
    public async Task RestartRepairsMissingTimerAndReconcilesOutageBeforeQuartzCanFire()
    {
        if (!OperatingSystem.IsLinux()) return;
        var ledger = new SqliteScheduleLedger(await Open());
        var plan = await Plan(ledger, Daily with { CatchUpMinutes = 0 });
        var clock = new TimerClock();
        var key = Projection.Key(plan);
        await using (var store = await TimerStore.OpenAsync(_folder.FullName, true, new(ledger, [_address], clock), clock, Token))
        {
            await Assert.ThrowsAsync<IOException>(() => TimerStore.OpenAsync(_folder.FullName, false, new(ledger, [_address], clock), clock, Token));
            await store.Scheduler.DeleteJob(new JobKey(_address.Schedule.ToString("N")), Token);
        }
        var repair = new Projection(ledger, [_address], clock);
        await using (var restored = await TimerStore.OpenAsync(_folder.FullName, false, repair, clock, Token))
        {
            Assert.NotNull(await restored.Scheduler.GetTrigger(key, Token));
            await restored.Scheduler.PauseTrigger(key, Token);
            await repair.ReconcileAsync(_address, false, Token);
            Assert.Equal(TriggerState.Normal, await restored.Scheduler.GetTriggerState(key, Token));
            // Crash between the app outbox commit and timer-store write.
            await Apply(ledger, plan.Version, new EditSchedule(Daily with { CatchUpMinutes = 0 }), Start);
        }
        clock.Now = plan.Next!.Resolved.AddDays(2);
        await using var fresh = await TimerStore.OpenAsync(_folder.FullName, false, new(ledger, [_address], clock), clock, Token);
        var current = await ledger.ReadAsync(_address, Token);
        Assert.Null(current.Waiting);
        Assert.True(current.Next!.Resolved > clock.Now);
        Assert.Null(await fresh.Scheduler.GetTrigger(key, Token));
        Assert.NotNull(await fresh.Scheduler.GetTrigger(Projection.Key(current), Token));
    }

    private sealed class StopAfterAdvance(CancellationTokenSource stop) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is ConversationDb db && db.ScheduleChanges.Local.Any(c => c.TimerGeneration != null))
                stop.Cancel();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CancelAfterLedgerCommitRepairsExactlyOneSuccessor()
    {
        if (!OperatingSystem.IsLinux()) return;
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var interrupted = new SqliteScheduleLedger(new SqliteAgentStore(store, new StopAfterAdvance(stop)));
        var clock = new TimerClock();
        var projection = new Projection(interrupted, [_address], clock);
        await using var timers = await TimerStore.OpenAsync(_folder.FullName, true, projection, clock, Token);
        var job = new JobKey(_address.Schedule.ToString("N"));
        clock.Now = plan.Next!.Resolved;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => projection.SignalAsync(job, Projection.Key(plan), stop.Token));
        var committed = await ledger.ReadAsync(_address, Token);
        Assert.Equal(plan.Next.Id, committed.Waiting!.Id);
        Assert.NotNull(await timers.Scheduler.GetTrigger(Projection.Key(plan), Token));
        await projection.ReconcileAsync(_address, false, Token);
        await projection.SignalAsync(job, Projection.Key(plan), Token);
        Assert.Equal(Projection.Key(committed), Assert.Single(await timers.Scheduler.GetTriggersOfJob(job, Token)).Key);
        Assert.Equal(committed.Version, (await ledger.ReadAsync(_address, Token)).Version);
    }

    [Theory]
    [InlineData("ALTER TABLE QRTZ_TRIGGERS ADD COLUMN UNKNOWN TEXT")]
    [InlineData("UPDATE QRTZ_JOB_DETAILS SET JOB_CLASS_NAME = 'unknown'")]
    public async Task ExistingUnknownSchemaOrJobIsNeverBootstrappedOrReset(string mutation)
    {
        if (!OperatingSystem.IsLinux()) return;
        var ledger = new SqliteScheduleLedger(await Open());
        var clock = new TimerClock();
        await Plan(ledger, Daily);
        var path = Path.Combine(_folder.FullName, "timers.sqlite");
        await using (var store = await TimerStore.OpenAsync(_folder.FullName, true, new(ledger, [_address], clock), clock, Token)) { }
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = mutation;
            cmd.ExecuteNonQuery();
        }
        var bytes = await File.ReadAllBytesAsync(path, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => TimerStore.OpenAsync(_folder.FullName, false, new(ledger, [_address], clock), clock, Token));
        await Assert.ThrowsAsync<IOException>(() => TimerStore.OpenAsync(_folder.FullName, true, new(ledger, [_address], clock), clock, Token));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Token));
    }
}
