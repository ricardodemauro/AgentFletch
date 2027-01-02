using System.Data.Common;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private sealed class Clock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    private static WakeGrant Grant(Wake wake, AgentRegistry registry) =>
        new(wake, registry.Get(wake.Root.Agent), _ => true);

    private static AgentRegistry Registry(ScriptedChatClient model, AgentMiddleware? middleware = null) =>
        new([new AgentRegistration(new AgentDefinition("News", "Synthetic only", model, middleware: middleware,
            limits: new RunLimits(maxModelCalls: 1, maxToolCalls: 0)))]);

    private static ChatScript Reply(string text, ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }], barrier);

    private async Task<Wake> Due(SqliteScheduleLedger ledger, ScheduleSnapshot plan, long threadRevision)
    {
        var next = plan.Next!;
        var signal = await Apply(ledger, plan.Version, new AdvancePlan(plan.Generation, next.Id, false), next.Resolved);
        return new(_address, plan.Root, next.Id, next.Revision, signal.Version, threadRevision);
    }

    [Fact]
    public async Task AdmissionHistoryIsOwnerScopedAndStableAcrossNewerRunsAndEdits()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        var plan = await Plan(ledger, Daily);
        using var model = new ScriptedChatClient(Reply("First"), Reply("Second"), Reply("Third"));
        var registry = Registry(model);
        var midnight = Start.AddDays(1);
        async Task<Guid> Admit(DateTimeOffset now)
        {
            var state = await ledger.ReadAsync(_address, Token);
            var request = await Apply(ledger, state.Version, new ManualWake(), now);
            var snapshot = await (await Open()).ReadAsync(plan.Root.ThreadId, Token);
            var wake = new Wake(_address, plan.Root, request.Changes.Single().Id, 1, request.Version, snapshot.Thread.Revision);
            var result = await ledger.AdmitAsync(wake, registry, Grant(wake, registry), new Clock(now), Token);
            return result.Receipt.RunId!.Value;
        }
        var first = await Admit(midnight.AddTicks(-1));
        var second = await Admit(midnight.AddTicks(-1));
        var page = await ledger.RunsAsync(_address.Owner, null, null, null, null, null, 1, Token);
        Assert.Equal(second, Assert.Single(page).Run);
        var third = await Admit(midnight);
        var version = (await ledger.ReadAsync(_address, Token)).Version;
        await Apply(ledger, version, new PausePlanning(), midnight);
        await Apply(ledger, version + 1, new EditSchedule(Daily with { Title = "Updated" }), midnight);
        await Apply(ledger, version + 2, new ArchiveSchedule(), midnight);
        var older = await ledger.RunsAsync(_address.Owner, _address.Schedule, "News", new(2026, 1, 1), true, second, 10, Token);
        Assert.Equal(first, Assert.Single(older).Run);
        Assert.Equal(third, Assert.Single(await ledger.RunsAsync(_address.Owner, null, null, new(2026, 1, 2), null, null, 10, Token)).Run);
        Assert.Empty(await ledger.RunsAsync(Guid.NewGuid(), _address.Schedule, null, null, null, null, 10, Token));
        Assert.Empty(await ledger.RunsAsync(_address.Owner, null, null, null, false, null, 10, Token));
    }

    [Fact]
    public async Task OneWinningLeaseAndBoundedContextOnTheNextDate()
    {
        var store = await Open();
        var a = new SqliteScheduleLedger(store);
        var b = new SqliteScheduleLedger(await Open());
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Reply("Monday", gate), Reply("Tuesday"));
        var registry = Registry(model);
        var plan = await Plan(a, Daily);
        var wake = await Due(a, plan, 0);
        var clock = new Clock(plan.Next!.Resolved);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        Task<Admission> Compete(SqliteScheduleLedger ledger) => Task.Run(() =>
            ledger.AdmitAsync(wake, registry, Grant(wake, registry), clock, limit.Token), limit.Token);
        var one = Compete(a);
        var two = Compete(b);
        try
        {
            await gate.Entered.WaitAsync(limit.Token);
            var observed = await await Task.WhenAny(one, two).WaitAsync(limit.Token);
            Assert.Null(observed.Execution);
            Assert.Equal(clock.GetUtcNow().AddMinutes(20), observed.Receipt.Deadline);
            var live = await store.ReadAsync(plan.Root.ThreadId, Token);
            Assert.Equal(observed.Receipt.RunId, live.Thread.ActiveRunId);
            Assert.Empty(live.Messages);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnqueueAsync(plan.Root.ThreadId,
                "News", QueuedInputKind.Steering, "human", null, new(), Token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecoverInterruptedRunAsync(
                plan.Root.ThreadId, observed.Receipt.RunId!.Value, live.Thread.Revision, Token).AsTask());
        }
        finally { gate.Release(); }
        var winner = Assert.Single(await Task.WhenAll(one, two), x => x.Execution != null);
        Assert.Equal(RunStatus.Completed, winner.Execution!.Run.Status);
        Assert.Equal(winner.Receipt.RunId, winner.Execution.Run.Id);
        Assert.Single(model.Requests);
        var later = await b.ReadAsync(_address, Token);
        Assert.Null(later.Waiting);
        Assert.Equal(plan.Generation + 1, later.Generation);
        var snapshot = await store.ReadAsync(plan.Root.ThreadId, Token);
        var wake2 = await Due(b, later, snapshot.Thread.Revision);
        var second = await b.AdmitAsync(wake2, registry, Grant(wake2, registry), new Clock(later.Next!.Resolved), Token);
        Assert.NotEqual(winner.Receipt.RunId, second.Receipt.RunId);
        var reopened = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var replay = await new SqliteScheduleLedger(reopened).AdmitAsync(wake, registry, null, clock, Token);
        Assert.Null(replay.Execution);
        Assert.Equal(winner.Receipt.RunId, replay.Receipt.RunId);
        var journal = await reopened.ReadAsync(wake.Root.ThreadId, Token);
        Assert.Equal([winner.Execution.Run.Id, second.Execution!.Run.Id], journal.Runs.Select(r => r.Id));
        Assert.Equal([MessageRole.Assistant, MessageRole.Assistant], journal.Messages.Select(m => m.Role));
        Assert.Equal(2, model.Requests.Length);
        var brief = "Host instruction\n" + Daily.Instruction;
        Assert.Equal([new AgentIdentity("News", "News").Compose("Synthetic only"), brief, "Monday", brief], model.Requests[1].Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task RevocationAndStaleClaimsWriteNothingAndRunMiddlewareStillAuthorizes()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        var clock = new Clock(plan.Next!.Resolved);
        using var model = new ScriptedChatClient();
        RunContext? seen = null;
        var registry = Registry(model, new AgentMiddleware(run: [(context, _, _) =>
        {
            seen = context;
            return ValueTask.CompletedTask;
        }]));
        foreach (var invalid in new[] { wake with { ExpectedVersion = 0 }, wake with { ExpectedThreadRevision = 1 },
            wake with { Root = wake.Root with { Binding = "other" } } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.AdmitAsync(invalid, registry, Grant(invalid, registry), clock, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.AdmitAsync(wake, registry, null, clock, Token));
        Assert.Empty((await store.ReadAsync(plan.Root.ThreadId, Token)).Runs);
        Assert.Equal(wake.ExpectedVersion, (await ledger.ReadAsync(_address, Token)).Version);
        var result = await ledger.AdmitAsync(wake, registry, Grant(wake, registry), clock, Token);
        Assert.Equal(result.Receipt.RunId, seen!.RunId);
        Assert.True(seen.IsHostInitiated);
        Assert.Equal(Daily.Instruction, seen.Input);
        Assert.Equal(RunFailure.Rejected, result.Execution!.Run.Failure);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task DelayedTimerFencesAnOvertakenWakeButLeavesManualWorkIndependent()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var pending = await Due(ledger, plan, 0);
        var newer = (await ledger.ReadAsync(_address, Token)).Next!;
        var clock = new Clock(newer.Resolved);
        using var model = new ScriptedChatClient(Reply("manual"));
        var registry = Registry(model);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ledger.AdmitAsync(pending, registry, Grant(pending, registry), clock, Token));
        Assert.Empty(model.Requests);
        Assert.Empty((await store.ReadAsync(plan.Root.ThreadId, Token)).Runs);
        var manual = await Apply(ledger, pending.ExpectedVersion, new ManualWake(), newer.Resolved);
        var request = pending with { Occurrence = Assert.Single(manual.Changes).Id, ExpectedVersion = manual.Version };
        var admitted = await ledger.AdmitAsync(request, registry, Grant(request, registry), clock, Token);
        Assert.Equal(RunStatus.Completed, admitted.Execution!.Run.Status);
        var signal = new AdvancePlan(plan.Generation + 1, newer.Id, false);
        var advanced = await Apply(ledger, admitted.Receipt.Version, signal, newer.Resolved);
        Assert.Equal(pending.Occurrence, Assert.Single(advanced.Changes, s => s.State == SlotState.Superseded).Id);
        Assert.Equal(newer.Id, advanced.Replacement);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task CancellationAfterAdmissionSettlesOnceAndRetainsReceipt()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        var clock = new Clock(plan.Next!.Resolved);
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Reply("partial", gate));
        using var spans = new SettlementSpans();
        List<RunMeasurement> records = [];
        var registry = Registry(model, new() { Telemetry = new(records.Add) { EnableDiagnostics = true } });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var active = ledger.AdmitAsync(wake, registry, Grant(wake, registry), clock, stop.Token);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(20), Token);
            await stop.CancelAsync();
            var cancelled = await active.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Equal(RunStatus.Cancelled, cancelled.Execution!.Run.Status);
            var state = await store.ReadAsync(plan.Root.ThreadId, Token);
            Assert.Null(state.Thread.ActiveRunId);
            Assert.Empty(state.Messages);
            Assert.Equal(cancelled.Receipt.RunId, Assert.Single(state.Runs).Id);
            Assert.Null((await ledger.AdmitAsync(wake, registry, Grant(wake, registry), clock, Token)).Execution);
            Assert.Equal(RunStatus.Cancelled, Assert.Single(records).Status);
            var span = spans.Single(records[0].RunId);
            Assert.Equal("Cancelled", span.GetTagItem("outcome"));
            Assert.Equal(wake.Address.Schedule.ToString(), span.GetTagItem("schedule.id"));
            Assert.Equal(wake.Occurrence.ToString(), span.GetTagItem("occurrence.id"));
            Assert.Single(model.Requests);
        }
        finally { gate.Release(); }
    }

    private sealed class LostAdmission : DbTransactionInterceptor
    {
        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (eventData.Context is ConversationDb db && db.ScheduleChanges.Local.Any(c => c.AdmittedOccurrence != null))
                throw new IOException("Lost admission response.");
        }
    }

    [Fact]
    public async Task LostCommitResponseIsObservationOnlyAndRequiresExplicitRecovery()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var manual = await Apply(ledger, plan.Version, new ManualWake(), Start);
        var wake = new Wake(_address, plan.Root, Assert.Single(manual.Changes).Id, 1, manual.Version, 0);
        var clock = new Clock(Start);
        using var model = new ScriptedChatClient();
        List<RunMeasurement> records = [];
        var registry = Registry(model, new() { Telemetry = new(records.Add) });
        var faulty = new SqliteScheduleLedger(new SqliteAgentStore(store, new LostAdmission()));
        var proof = await faulty.AdmitAsync(wake, registry, Grant(wake, registry), clock, Token);
        Assert.Null(proof.Execution);
        var reopened = await Open();
        var live = await reopened.ReadAsync(plan.Root.ThreadId, Token);
        Assert.Equal(proof.Receipt.RunId, live.Thread.ActiveRunId);
        var overdue = new Clock(Start.AddMinutes(3));
        Assert.Equal(WakeStatus.RecoveryRequired, (await ledger.ReadRunAsync(_address, proof.Receipt.RunId!.Value, overdue, Token)).Status);
        await reopened.RecoverInterruptedRunAsync(plan.Root.ThreadId, proof.Receipt.RunId!.Value, live.Thread.Revision, Token);
        Assert.Null((await ledger.AdmitAsync(wake, registry, Grant(wake, registry), clock, Token)).Execution);
        Assert.Equal(RunStatus.Interrupted, Assert.Single((await store.ReadAsync(plan.Root.ThreadId, Token)).Runs).Status);
        Assert.Empty(model.Requests);
        Assert.Empty(records);
    }
}
