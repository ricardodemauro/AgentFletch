using System.Data.Common;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private async Task<ScheduleRoot> ScriptDraft(SqliteScheduleLedger ledger)
    {
        await Apply(ledger, 0, new Provision("News", ScriptPermit.Profile, Daily), Start);
        var root = (await ledger.ReadAsync(_address, Token)).Root;
        await Apply(ledger, 1, new ConfirmRoot(root), Start);
        return root;
    }

    [Fact]
    public async Task ScriptPermissionSurvivesRestartButNeverTransfersAcrossGrantOrRevision()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        var root = await ScriptDraft(ledger);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ledger, 2, new BeginPlanning(), Start));
        var approval = await Apply(ledger, 2, new ApproveScript(60), Start);
        Assert.Equal(ScheduleState.Paused, approval.State);
        await Apply(ledger, 3, new BeginPlanning(), Start);
        var request = await Apply(ledger, 4, new ManualWake(), Start);
        var fresh = new SqliteScheduleLedger(await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token));
        var permit = (await fresh.ReadAsync(_address, Token)).Permit!;
        Assert.Equal(approval.Permit, permit);
        var wake = new Wake(_address, root, request.Changes.Single().Id, 1, 5, 0);
        using var model = new ScriptedChatClient(Reply("Synthetic"));
        var registry = Registry(model);
        var grant = Grant(wake, registry) with { Permit = permit };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fresh.AdmitAsync(wake, registry, grant, new Clock(permit.Expires), Token));
        var revoked = await Apply(fresh, 5, new RevokeScript(permit.Id), permit.Expires);
        Assert.Contains(revoked.Changes, x => x.Id == wake.Occurrence && x.State == SlotState.Skipped);
        var next = await Apply(fresh, 6, new ApproveScript(60), permit.Expires);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ledger, 7, new RevokeScript(permit.Id), permit.Expires));
        await Apply(fresh, 7, new BeginPlanning(), permit.Expires);
        var manual = await Apply(fresh, 8, new ManualWake(), permit.Expires);
        var updated = wake with { ExpectedVersion = 9, Occurrence = manual.Changes.Single().Id };
        var now = new Clock(permit.Expires);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.AdmitAsync(updated, registry,
            grant with { Wake = updated, Permit = next.Permit! with { Id = permit.Id } }, now, Token));
        Assert.Empty(model.Requests);
        var success = await fresh.AdmitAsync(updated, registry, grant with { Wake = updated, Permit = next.Permit }, now, Token);
        Assert.Equal(RunStatus.Completed, success.Execution!.Run.Status);
        Assert.Equal(next.Permit!.Reserve(), success.Receipt.Permit);
        await Apply(fresh, 10, new PausePlanning(), permit.Expires);
        await Apply(fresh, 11, new EditSchedule(Daily), permit.Expires);
        Assert.Null((await fresh.ReadAsync(_address, Token)).Permit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(fresh, 12, new BeginPlanning(), permit.Expires));
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task OfflineRetirementPreservesCursorForOnlyTheLatestEligibleWake()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        await ScriptDraft(ledger);
        await Apply(ledger, 2, new EditSchedule(Daily with { Cadence = new Elapsed(Start, 5), CatchUpMinutes = 5 }), Start);
        await Apply(ledger, 3, new ApproveScript(60), Start);
        var plan = await Apply(ledger, 4, new BeginPlanning(), Start);
        var due = await Apply(ledger, 5, new AdvancePlan(plan.TimerGeneration!.Value, plan.Next!.Id, false), Start.AddMinutes(5));
        await Apply(ledger, 6, new ManualWake(), Start.AddMinutes(5));
        var now = Start.AddMinutes(21);
        var retired = await Apply(ledger, 7, new RetirePendingScript(), now);
        Assert.Equal(2, retired.Changes.Length);
        Assert.All(retired.Changes, slot => Assert.Equal(SlotState.Skipped, slot.State));
        var fresh = await ledger.ReadAsync(_address, Token);
        Assert.Null(fresh.Manual);
        Assert.Null(fresh.Waiting);
        Assert.Equal(due.Next, fresh.Next);
        Assert.Equal(due.Recorded, fresh.Cursor);
        await Apply(ledger, 8, new AdvancePlan(fresh.Generation, fresh.Next!.Id, true), now);
        Assert.Equal(Start.AddMinutes(20), (await ledger.ReadAsync(_address, Token)).Waiting!.Resolved);
    }

    [Fact]
    public async Task ManualAndTimedAdmissionsShareReservationsAcrossReopen()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        var root = await ScriptDraft(ledger);
        await Apply(ledger, 2, new ApproveScript(600), Start);
        await Apply(ledger, 3, new BeginPlanning(), Start);
        using var model = new ScriptedChatClient(Reply("A"), Reply("B"), Reply("C"));
        var registry = Registry(model);
        var now = Start.AddHours(8);
        for (var index = 0; index < ScriptPermit.RunLimit; ++index)
        {
            var store = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
            ledger = new(store);
            var plan = await ledger.ReadAsync(_address, Token);
            Assert.Equal(index, plan.Permit!.Reserved);
            ScheduleCommand command = index == 0 ? new AdvancePlan(plan.Generation, plan.Next!.Id, false) : new ManualWake();
            await Apply(ledger, plan.Version, command, now);
            plan = await ledger.ReadAsync(_address, Token);
            var wake = new Wake(_address, root, (plan.Waiting ?? plan.Manual)!.Id, plan.Revision, plan.Version,
                (await store.ReadAsync(root.ThreadId, Token)).Thread.Revision);
            var grant = Grant(wake, registry) with { Permit = plan.Permit };
            var peer = new SqliteScheduleLedger(await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token));
            Task<Admission> Race(SqliteScheduleLedger contender) => Task.Run(() =>
                contender.AdmitAsync(wake, registry, grant, new Clock(now), Token), Token);
            var results = await Task.WhenAll(Race(ledger), Race(peer));
            Assert.Equal(RunStatus.Completed, Assert.Single(results, r => r.Execution != null).Execution!.Run.Status);
            Assert.Equal(results[0].Receipt.RunId, results[1].Receipt.RunId);
        }
        var exhausted = await ledger.ReadAsync(_address, Token);
        Assert.Equal(3, exhausted.Permit!.Reserved);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ledger, exhausted.Version, new ManualWake(), now));
        Assert.Equal(3, model.Requests.Length);
    }

    private sealed class AfterAdmission(Func<Task> change) : DbTransactionInterceptor
    {
        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (eventData.Context is ConversationDb db && db.Runs.Local.Any(r => r.Status == RunStatus.Running))
                change().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task RevocationAfterLeaseCommitPreventsEvenFirstScriptCall()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        var root = await ScriptDraft(ledger);
        var permit = (await Apply(ledger, 2, new ApproveScript(5), Start)).Permit!;
        await Apply(ledger, 3, new BeginPlanning(), Start);
        var request = await Apply(ledger, 4, new ManualWake(), Start);
        var wake = new Wake(_address, root, request.Changes.Single().Id, 1, 5, 0);
        var hook = new AfterAdmission(() => Apply(ledger, 6, new RevokeScript(permit.Id), Start));
        var other = new SqliteScheduleLedger(new SqliteAgentStore(await Open(), hook));
        using var model = new ScriptedChatClient();
        var registry = Registry(model);
        var result = await other.AdmitAsync(wake, registry, Grant(wake, registry) with { Permit = permit }, new Clock(Start), Token);
        Assert.Equal(RunFailure.Rejected, result.Execution!.Run.Failure);
        Assert.Null((await ledger.ReadAsync(_address, Token)).Permit);
        Assert.Empty(model.Requests);
    }
}
