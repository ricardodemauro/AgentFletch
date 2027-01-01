using static AgentFletch.IntegrationTests.ScheduleProbes;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.UnitTests.TestSupport;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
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
        using var spans = new SettlementSpans();
        List<RunMeasurement> records = [];
        var registry = WithProbe(model, probe, telemetry: new(records.Add) { EnableDiagnostics = true });
        var grant = new WakeGrant(wake, registry.Get("News"), _ => true, probe);
        var pending = ledger.AdmitAsync(wake, registry, grant, clock, Token);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(15), Token);
            clock.Advance(TimeSpan.FromSeconds(59));
            var run = (await store.ReadAsync(wake.Root.ThreadId, Token)).Thread.ActiveRunId!.Value;
            Assert.Equal(WakeStatus.Running, (await ledger.ReadRunAsync(_address, run, clock, Token)).Status);
            clock.Advance(TimeSpan.FromSeconds(1), deliver);
            if (deliver) await pending.WaitAsync(TimeSpan.FromSeconds(15), Token);
        }
        finally { gate.Release(); }
        var result = await pending;
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), result.Receipt.EffectiveDeadline);
        Assert.Equal(RunFailure.Timeout, Assert.Single(records).Failure);
        var span = spans.Single(records[0].RunId);
        Assert.Equal("Timeout", span.GetTagItem("outcome"));
        Assert.Equal(wake.Address.Schedule.ToString(), span.GetTagItem("schedule.id"));
        Assert.Equal(wake.Occurrence.ToString(), span.GetTagItem("occurrence.id"));
        Assert.Equal(RunFailure.Timeout, result.Execution!.Run.Failure);
        Assert.Equal(WakeStatus.TimedOut, (await ledger.ReadRunAsync(_address, result.Receipt.RunId!.Value, clock, Token)).Status);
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
        List<RunMeasurement> records = [];
        var registry = WithProbe(model, probe, telemetry: new(records.Add));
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
                (await observer.ReadRunAsync(_address, proof.Receipt.RunId!.Value, clock, limit.Token)).Status != WakeStatus.TimeoutPending)
                await Task.Delay(10, limit.Token);
            Assert.False(pending.IsCompleted);
            Assert.False(limit.IsCancellationRequested);
            var live = await reopened.ReadAsync(plan.Root.ThreadId, limit.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RecoverInterruptedRunAsync(
                plan.Root.ThreadId, proof.Receipt.RunId!.Value, live.Thread.Revision, limit.Token).AsTask());
        }
        finally { release.TrySetResult(); }
        var ended = await pending.WaitAsync(limit.Token);
        var terminal = Assert.Single(records);
        Assert.Equal(RunFailure.Timeout, terminal.Failure);
        var receipt = Assert.Single(terminal.Receipts);
        Assert.True(receipt.Dispatched);
        Assert.Equal(InvocationStatus.Uncertain, receipt.Status);
        Assert.Equal(RunFailure.Timeout, ended.Execution!.Run.Failure);
        var fresh = new SqliteScheduleLedger(await Open());
        var evidence = await fresh.ReadRunAsync(_address, ended.Execution.Run.Id, clock, Token);
        Assert.Equal(WakeStatus.TimedOut, evidence.Status);
        Assert.True(evidence.EffectHold);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            fresh.ReadRunAsync(_address with { Owner = Guid.NewGuid() }, evidence.Run, clock, Token));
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
