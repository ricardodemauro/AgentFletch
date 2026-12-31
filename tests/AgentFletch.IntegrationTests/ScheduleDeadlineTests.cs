using AgentFletch.Scheduling.Sqlite;
using AgentFletch.UnitTests.TestSupport;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    // Advance monotonic time independently of wall time and callback delivery.
    private sealed class ManualClock(DateTimeOffset instant) : TimeProvider
    {
        private long _elapsed;
        private Alarm? _alarm;
        public override DateTimeOffset GetUtcNow() => instant;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsed);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException();
            return _alarm = new Alarm(callback, state, GetTimestamp() + dueTime.Ticks);
        }

        public void Advance(TimeSpan elapsed, bool deliver = true)
        {
            if (Interlocked.Add(ref _elapsed, elapsed.Ticks) >= _alarm!.Due && deliver)
                _alarm.Fire();
        }

        private sealed class Alarm(TimerCallback callback, object? state, long due) : ITimer
        {
            private int _done;
            public long Due => due;
            public void Fire() { if (Interlocked.Exchange(ref _done, 1) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _done, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShorterScheduleDeadlineFencesToolEvenWithLateAlarm(bool deliver)
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily with { TimeoutMinutes = 1 });
        var wake = await Due(ledger, plan, 0);
        var clock = new ManualClock(plan.Next!.Resolved);
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(RequestProbe(gate));
        var probe = new Probe(_ => Task.CompletedTask);
        var registry = WithProbe(model, probe);
        var grant = new WakeGrant(wake, registry.Get("News"), _ => true, probe);
        var pending = ledger.AdmitAsync(wake, registry, grant, clock, Token);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(15), Token);
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(WakeStatus.Running, await ledger.StatusAsync(_address, wake.Occurrence, clock, Token));
            clock.Advance(TimeSpan.FromSeconds(1), deliver);
            if (deliver) await pending.WaitAsync(TimeSpan.FromSeconds(15), Token);
        }
        finally { gate.Release(); }
        var result = await pending;
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), result.Receipt.EffectiveDeadline);
        Assert.Equal(RunFailure.Timeout, result.Execution!.Run.Failure);
        Assert.Equal(WakeStatus.TimedOut, await ledger.StatusAsync(_address, wake.Occurrence, clock, Token));
        Assert.Single(model.Requests);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task PausingDoesNotAbortAndTimeoutRetainsLeaseThenHoldsUncertainToolAcrossReopen()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        var clock = new ManualClock(plan.Next!.Resolved);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(token => { entered.SetResult(token); return release.Task; });
        using var model = new ScriptedChatClient(RequestProbe());
        var registry = WithProbe(model, probe);
        var grant = new WakeGrant(wake, registry.Get("News"), _ => true, probe);
        var pending = ledger.AdmitAsync(wake, registry, grant, clock, limit.Token);
        try
        {
            var tool = await entered.Task.WaitAsync(limit.Token);
            var reopened = await Open();
            var observer = new SqliteScheduleLedger(reopened);
            var proof = await observer.AdmitAsync(wake, registry, null, clock, limit.Token);
            Assert.Null(proof.Execution);
            Assert.Equal(clock.GetUtcNow().AddMinutes(20), proof.Receipt.Deadline);
            Assert.Equal(clock.GetUtcNow().AddMinutes(2), proof.Receipt.EffectiveDeadline);
            await Apply(observer, proof.Receipt.Version, new Scheduling.PausePlanning(), clock.GetUtcNow());
            clock.Advance(TimeSpan.FromSeconds(119));
            Assert.False(tool.IsCancellationRequested);
            clock.Advance(TimeSpan.FromSeconds(1));
            while (!tool.IsCancellationRequested ||
                await observer.StatusAsync(_address, wake.Occurrence, clock, limit.Token) != WakeStatus.TimeoutPending)
                await Task.Delay(10, limit.Token);
            Assert.False(pending.IsCompleted);
            Assert.False(limit.IsCancellationRequested);
            var live = await reopened.ReadAsync(plan.Root.ThreadId, limit.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RecoverInterruptedRunAsync(
                plan.Root.ThreadId, proof.Receipt.RunId!.Value, live.Thread.Revision, limit.Token).AsTask());
        }
        finally { release.TrySetResult(); }
        var ended = await pending.WaitAsync(limit.Token);
        Assert.Equal(RunFailure.Timeout, ended.Execution!.Run.Failure);
        var fresh = new SqliteScheduleLedger(await Open());
        Assert.Equal(WakeStatus.EffectHold, await fresh.StatusAsync(_address, wake.Occurrence, clock, Token));
        Assert.Null((await fresh.AdmitAsync(wake, registry, grant, clock, Token)).Execution);
        var paused = await fresh.ReadAsync(_address, Token);
        await Apply(fresh, paused.Version, new Scheduling.BeginPlanning(), clock.GetUtcNow());
        var later = await fresh.ReadAsync(_address, Token);
        var next = await Due(fresh, later, (await store.ReadAsync(plan.Root.ThreadId, Token)).Thread.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.AdmitAsync(next, registry,
            grant with { Wake = next }, new Clock(later.Next!.Resolved), Token));
        Assert.Equal(1, probe.Calls);
        Assert.Single(model.Requests);
    }
}
