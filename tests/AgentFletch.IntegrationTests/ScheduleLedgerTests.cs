using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly ScheduleAddress _address = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ScheduleDefinition Daily = new("News", "Review synthetic headlines",
        new Weekly("UTC", new(8, 0), [.. Enum.GetValues<DayOfWeek>()], GapPolicy.Skip, RepeatPolicy.Earlier), 60);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);

    private Task<SqliteAgentStore> Open() => SqliteAgentStore.OpenAsync(_folder.FullName, Token);

    private Task<ScheduleReceipt> Apply(IScheduleLedger ledger, long version, ScheduleCommand command,
        DateTimeOffset now, Guid? operation = null) =>
        ledger.ApplyAsync(_address, version, operation ?? Guid.NewGuid(), command, now, Token);

    private async Task<ScheduleSnapshot> Plan(IScheduleLedger ledger, ScheduleDefinition definition)
    {
        await Apply(ledger, 0, new Provision("News", "profile-v1", definition), Start);
        var root = (await ledger.ReadAsync(_address, Token)).Root;
        await Apply(ledger, 1, new ConfirmRoot(root), Start);
        await Apply(ledger, 2, new BeginPlanning(), Start);
        return await ledger.ReadAsync(_address, Token);
    }

    [Fact]
    public async Task PendingRootSurvivesReopenWithoutInteractiveAuthority()
    {
        var first = new SqliteScheduleLedger(await Open());
        var command = new Provision("News", "profile-v1", Daily);
        var provision = await Apply(first, 0, command, Start);
        var original = await first.ReadAsync(_address, Token);
        var store = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var ledger = new SqliteScheduleLedger(store);
        await Apply(ledger, 0, command, Start.AddDays(1), provision.Operation);
        var pending = await ledger.ReadAsync(_address, Token);
        Assert.Equal(original.Root, pending.Root);
        Assert.Equal(ScheduleState.Pending, pending.State);
        Assert.Null(pending.Next);
        var thread = pending.Root.ThreadId;
        using (var db = store.OpenContext())
            Assert.Equal(thread, (await db.Threads.SingleAsync(Token)).Id);
        var foreign = _address with { Owner = Guid.NewGuid() };
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ledger.HistoryAsync(foreign, 0, 1, Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ledger.ApplyAsync(foreign, 1, Guid.NewGuid(), new ConfirmRoot(pending.Root), Start, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ledger, 1, new BeginPlanning(), Start));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ledger, 1, new ConfirmRoot(pending.Root with { Binding = "different" }), Start));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.StartRunAsync(new(Guid.NewGuid(), thread, "prompt", RunStatus.Created), 0, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ClearQueueAsync(thread, Token).AsTask());
        Assert.Empty((await store.ReadAsync(thread, Token)).Runs);
    }

    [Fact]
    public async Task ConcurrentEditPreservesSlotAndFencesOldSignalThroughPauseAndArchive()
    {
        var a = new SqliteScheduleLedger(await Open());
        var b = new SqliteScheduleLedger(await Open());
        var original = await Plan(a, Daily);
        var next = original.Next!;
        async Task<bool> Edit(IScheduleLedger ledger, string title)
        {
            try { await Apply(ledger, 3, new EditSchedule(Daily with { Title = title }), Start.AddHours(1)); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var winners = await Task.WhenAll(Task.Run(() => Edit(a, "A"), Token), Task.Run(() => Edit(b, "B"), Token));
        Assert.Single(winners, x => x);
        var edited = await a.ReadAsync(_address, Token);
        Assert.Equal(next.Id, edited.Next!.Id);
        Assert.Equal(2, edited.Next.Revision);
        Assert.Equal("News", (await b.RevisionAsync(_address, 1, Token)).Title);
        Assert.Equal(20, edited.Definition.TimeoutMinutes);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Apply(b, 4, new AdvancePlan(original.Generation, next.Id, false), next.Resolved));
        var pause = await Apply(a, 4, new PausePlanning(), Start.AddHours(2));
        Assert.Null(pause.Next);
        Assert.NotNull(pause.TimerGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(a, 5, new ManualWake(), next.Resolved));
        var resumed = await Apply(b, 5, new BeginPlanning(), Start.AddDays(20).AddHours(9));
        Assert.Equal(Start.AddDays(21).AddHours(8), resumed.Next!.Resolved);
        var archive = await Apply(a, 6, new ArchiveSchedule(), resumed.Recorded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(a, 7, new BeginPlanning(), resumed.Recorded));
        Assert.Equal(archive.Version, Assert.Single(await b.HistoryAsync(_address, 6, 10, Token)).Version);
    }

    [Fact]
    public async Task LateSignalCoalescesEvenWithRecoveryDisabledAndEditAccountsForBoundary()
    {
        var ledger = new SqliteScheduleLedger(await Open());
        var plan = await Plan(ledger, Daily with { Cadence = new Elapsed(Start, 1), CatchUpMinutes = 0 });
        var first = await Apply(ledger, 3, new AdvancePlan(plan.Generation, plan.Next!.Id, false), Start.AddMinutes(1));
        var late = await Apply(ledger, 4, new AdvancePlan(first.TimerGeneration!.Value, first.Next!.Id, false), Start.AddMinutes(3));
        Assert.Equal(Start.AddMinutes(3), (await ledger.ReadAsync(_address, Token)).Waiting!.Resolved);
        Assert.Equal(plan.Next.Id, Assert.Single(late.Changes, s => s.State == SlotState.Superseded).Id);
        var recovery = await Apply(ledger, 5, new AdvancePlan(late.TimerGeneration!.Value, late.Next!.Id, true), Start.AddMinutes(5));
        Assert.DoesNotContain(recovery.Changes, x => x.State == SlotState.Waiting);
        var edit = await Apply(ledger, 6, new EditSchedule(Daily), Start.AddMinutes(8));
        Assert.Equal(new SkippedRange(1, Start.AddMinutes(6), Start.AddMinutes(8), true), edit.Misses);
        Assert.Equal(Start.AddHours(8), edit.Next!.Resolved);
    }

    [Fact]
    public async Task LatestOnlyReconciliationRetainsManualReceiptAndRollsBackFailedOutbox()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var initial = await Plan(ledger, Daily with { Cadence = new Elapsed(Start, 90) });
        var manual = await Apply(ledger, 3, new ManualWake(), Start);
        var first = new AdvancePlan(initial.Generation, initial.Next!.Id, false);
        var due = initial.Next.Resolved;
        var waiting = await Apply(ledger, 4, first, due);
        var late = new AdvancePlan(waiting.TimerGeneration!.Value, waiting.Next!.Id, true);
        var later = Start.AddYears(3).AddMinutes(60);
        using (var db = store.OpenContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER FailHistory BEFORE INSERT ON ScheduleChanges BEGIN SELECT RAISE(ABORT, 'test'); END;", Token);
        await Assert.ThrowsAsync<DbUpdateException>(() => Apply(ledger, 5, late, later));
        var reopened = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var other = new SqliteScheduleLedger(reopened);
        var prior = await other.ReadAsync(_address, Token);
        Assert.Equal(initial.Next.Id, prior.Waiting!.Id);
        Assert.Equal(waiting.Next.Id, prior.Next!.Id);
        Assert.Equal(5, prior.Version);
        using (var db = reopened.OpenContext())
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER FailHistory", Token);
        var updated = await Apply(other, 5, late, later);
        Assert.Equal(new SkippedRange(1, waiting.Next.Resolved, later.AddMinutes(-60), false), updated.Misses);
        Assert.Equal(initial.Next.Id, Assert.Single(updated.Changes, s => s.State == SlotState.Superseded).Id);
        Assert.Equal(updated.Replacement, (await ledger.ReadAsync(_address, Token)).Waiting!.Id);
        var replay = await Apply(other, 3, new ManualWake(), later, manual.Operation);
        Assert.Equal(Assert.Single(manual.Changes), Assert.Single(replay.Changes));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(other, 3, new PausePlanning(), later, manual.Operation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(other, 6, first, later));
        var missed = await Apply(other, 6, new AdvancePlan(updated.TimerGeneration!.Value, updated.Next!.Id, true),
            updated.Next.Resolved.AddMinutes(61));
        Assert.Equal(SlotState.Skipped, missed.Changes[0].State);
        Assert.Equal(updated.Replacement, (await ledger.ReadAsync(_address, Token)).Waiting!.Id);
        Assert.Equal(7, (await ledger.HistoryAsync(_address, 0, 100, Token)).Count);
        Assert.Empty((await store.ReadAsync(initial.Root.ThreadId, Token)).Runs);
    }
}
