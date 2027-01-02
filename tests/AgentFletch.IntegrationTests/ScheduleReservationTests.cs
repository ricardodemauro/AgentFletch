using System.Data.Common;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    // Test-only composition at the actual lease/receipt SaveChanges boundary.
    // The scripted reply is local and unrelated to the simulated debit.
    private sealed class StageReservation(ReservationTerms terms, long? estimate, bool rollback) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken token = default)
        {
            var db = (ConversationDb)data.Context!;
            var admission = db.ScheduleChanges.Local.SingleOrDefault(c => c.AdmittedOccurrence != null);
            if (admission != null && db.Entry(admission).State == EntityState.Added)
                await new ReservationKey(terms, admission.AdmittedOccurrence!.Value, admission.RunId!.Value)
                    .StageAsync(db, estimate, token);
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken token = default) =>
            rollback ? throw new IOException("Interrupt before commit") : ValueTask.FromResult(result);
    }

    private async Task<Wake> ManualAsync(SqliteScheduleLedger ledger, DateTimeOffset now)
    {
        var plan = await ledger.ReadAsync(_address, Token);
        var request = await Apply(ledger, plan.Version, new ManualWake(), now);
        var snapshot = await (await Open()).ReadAsync(plan.Root.ThreadId, Token);
        return new(_address, plan.Root, request.Changes.Single().Id, plan.Revision, request.Version, snapshot.Thread.Revision);
    }

    private static ReservationTerms TermsFor(Wake wake) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        wake.Address, wake.Root, wake.Revision, Start, Start.AddDays(2), Start.AddDays(1), new(3, 100, 50, 900, 1800));

    private static Task<Admission> ReserveAsync(SqliteAgentStore store, Wake wake, AgentRegistry registry,
        ReservationTerms terms, DateTimeOffset now, long? estimate = 800, bool rollback = false) =>
        new SqliteScheduleLedger(new SqliteAgentStore(store, new StageReservation(terms, estimate, rollback)))
            .AdmitAsync(wake, registry, Grant(wake, registry), new Clock(now), Token);

    [Fact]
    public async Task ReservationFollowsAdmissionTransactionAndNeverRefunds()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        var now = plan.Next!.Resolved;
        var terms = TermsFor(wake);
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Reply("one", gate), Reply("two"));
        var registry = Registry(model);
        foreach (var bad in new[] { terms with { Expires = now }, terms with { Start = now.AddTicks(1) },
            terms with { Revision = 2 }, terms with { Address = new(Guid.NewGuid(), _address.Schedule) } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(store, wake, registry, bad, now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(store, wake, registry, terms, now, null));
        await Assert.ThrowsAsync<IOException>(() => ReserveAsync(store, wake, registry, terms, now, rollback: true));
        using (var proof = store.OpenContext())
        {
            Assert.Empty(await proof.ScheduleReservations.ToListAsync(Token));
            Assert.Empty(await proof.Runs.ToListAsync(Token));
        }
        Assert.Empty(model.Requests);

        var owner = new SqliteAgentStore(store, new StageReservation(terms, 800, false));
        Task<Admission> Race() => Task.Run(() => new SqliteScheduleLedger(owner)
            .AdmitAsync(wake, registry, Grant(wake, registry), new Clock(now), Token), Token);
        var tasks = new[] { Race(), Race() };
        ReservationKey key;
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(20), Token);
            var observer = await await Task.WhenAny(tasks).WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Null(observer.Execution);
            key = new(terms, wake.Occurrence, observer.Receipt.RunId!.Value);
            await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(store, new Clock(now), Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(owner, new Clock(now.AddMinutes(20)), Token));
            await key.MarkAsync(owner, new Clock(now), Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(owner, new Clock(now), Token));
        }
        finally { gate.Release(); }
        var admissions = await Task.WhenAll(tasks);
        Assert.Single(admissions, a => a.Execution != null);
        Assert.All(admissions, a => Assert.Equal(key.Run, a.Receipt.RunId));
        var debit = new Debit(20, 8, 100);
        Assert.True(await key.SettleAsync(store, debit, Token));
        var reopened = await Open();
        Assert.True(await key.SettleAsync(reopened, debit, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => key.SettleAsync(reopened, debit with { MicroUsd = 0 }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(reopened, new Clock(now), Token));

        var manual = await ManualAsync(ledger, now);
        var widened = terms with { Budget = terms.Budget with { TotalMicroUsd = long.MaxValue } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(reopened, manual, registry, widened, now));
        var second = await ReserveAsync(reopened, manual, registry, terms, now);
        var last = new ReservationKey(terms, manual.Occurrence, second.Receipt.RunId!.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => last.MarkAsync(reopened, new Clock(now.AddMinutes(20)), Token));
        await last.CancelUnsentAsync(reopened, Token);
        var exhausted = await ManualAsync(ledger, now);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(reopened, exhausted, registry, terms, now));
        using var db = reopened.OpenContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            (key with { Occurrence = last.Occurrence }).ObserveAsync(db, Token));
        Assert.Equal(100, (await key.ObserveAsync(db, Token)).Debit);
        var unsent = await last.ObserveAsync(db, Token);
        Assert.Equal(2, unsent.Ordinal);
        Assert.Null(unsent.Debit);
        Assert.Equal(2, model.Requests.Length);
    }

    [Fact]
    public async Task LostAdmissionCannotGrantDispatchOnReopen()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        await Plan(ledger, Daily);
        var wake = await ManualAsync(ledger, Start);
        var terms = TermsFor(wake) with { Expires = Start.AddMinutes(1) };
        using var model = new ScriptedChatClient();
        var registry = Registry(model);
        var first = await ReserveAsync(new SqliteAgentStore(store, new LostAdmission()), wake, registry, terms, Start);
        Assert.Null(first.Execution);
        var run = first.Receipt.RunId!.Value;
        var key = new ReservationKey(terms, wake.Occurrence, run);
        var reopened = await Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(reopened, new Clock(Start), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => (key with { Run = Guid.NewGuid() }).MarkAsync(reopened, new Clock(Start), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => (key with { Terms = TermsFor(wake) }).CancelUnsentAsync(reopened, Token));
        using var db = reopened.OpenContext();
        Assert.Equal("Reserved", (await key.ObserveAsync(db, Token)).State);
        Assert.Null((await ReserveAsync(reopened, wake, registry, terms, Start)).Execution);
        Assert.Empty(model.Requests);
    }

    // Stop after SQLite commits the terminal checkpoint but before the store
    // receives the acknowledgment and removes the process-local lease handle.
    private sealed class TerminalCommit(ManualResetEventSlim release) : DbTransactionInterceptor
    {
        internal readonly TaskCompletionSource<Guid> Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (eventData.Context is ConversationDb db &&
                db.Runs.Local.SingleOrDefault(r => r.Status == RunStatus.Completed) is { } run)
            {
                Committed.TrySetResult(run.Id);
                if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
            }
        }
    }

    [Fact]
    public async Task TerminalCommitFencesMarkerEvenBeforeLeaseCleanup()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        await Plan(ledger, Daily);
        var wake = await ManualAsync(ledger, Start);
        var terms = TermsFor(wake);
        using var release = new ManualResetEventSlim();
        var barrier = new TerminalCommit(release);
        var owner = new SqliteAgentStore(new SqliteAgentStore(store, barrier), new StageReservation(terms, 800, false));
        using var model = new ScriptedChatClient(Reply("local"));
        var registry = Registry(model);
        var task = Task.Run(() => new SqliteScheduleLedger(owner)
            .AdmitAsync(wake, registry, Grant(wake, registry), new Clock(Start), Token), Token);
        try
        {
            var run = await barrier.Committed.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.True(owner.OwnsRun(run));
            var key = new ReservationKey(terms, wake.Occurrence, run);
            await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(owner, new Clock(Start), Token));
            using var db = store.OpenContext();
            Assert.Equal("Reserved", (await key.ObserveAsync(db, Token)).State);
        }
        finally { release.Set(); }
        Assert.Equal(RunStatus.Completed, (await task).Execution!.Run.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingAndUnknownDebitBlockReplacementGrant(bool overrun)
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        await Plan(ledger, Daily);
        var wake = await ManualAsync(ledger, Start);
        var terms = TermsFor(wake) with { Expires = Start.AddMinutes(1) };
        var owner = new SqliteAgentStore(store, new StageReservation(terms, 800, false));
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Reply("local", gate));
        var registry = Registry(model);
        var task = new SqliteScheduleLedger(owner).AdmitAsync(wake, registry, Grant(wake, registry), new Clock(Start), Token);
        ReservationKey key;
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(20), Token);
            var run = (await store.ReadAsync(wake.Root.ThreadId, Token)).Thread.ActiveRunId!.Value;
            key = new(terms, wake.Occurrence, run);
            await Assert.ThrowsAsync<InvalidOperationException>(() => key.MarkAsync(owner, new Clock(terms.Expires), Token));
            await key.MarkAsync(owner, new Clock(Start), Token);
        }
        finally { gate.Release(); }
        await task;

        var next = await ManualAsync(ledger, terms.Expires);
        var replacement = TermsFor(next) with { Account = terms.Account };
        async Task Held(string state)
        {
            var reopened = await Open();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(reopened, next, registry, replacement, terms.Expires));
            using var db = reopened.OpenContext();
            Assert.Equal(state, (await key.ObserveAsync(db, Token)).State);
            Assert.Single(await db.ScheduleReservations.ToListAsync(Token));
        }
        await Held("Marked");
        Assert.False(await key.SettleAsync(store, overrun ? new Debit(1, 1, long.MaxValue) : null, Token));
        await Held("Uncertain");
        await Assert.ThrowsAsync<InvalidOperationException>(() => key.CancelUnsentAsync(store, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => key.SettleAsync(store, new Debit(1, 1, 1), Token));
        Assert.Single(model.Requests);
    }

    // Both independent contexts must reach the claim transaction before either
    // can acquire SQLite's writer lock. No ordering assumptions about the winner.
    private sealed class ClaimRace : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrived) == 2) _ready.SetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task TwoSchedulesShareOneUnresolvedAccountEvenWhenCommitAcknowledgmentIsLost()
    {
        var first = await Open();
        var second = await Open();
        var a = new SqliteScheduleLedger(first);
        var b = new SqliteScheduleLedger(second);
        await Plan(a, Daily);
        var earlierA = await ManualAsync(a, Start);
        var plan = await a.ReadAsync(_address, Token);
        var scheduled = await Due(a, plan, 0);
        var now = plan.Next!.Resolved;

        var address = new ScheduleAddress(_address.Owner, Guid.NewGuid());
        Task<ScheduleReceipt> Change(long version, ScheduleCommand command) =>
            b.ApplyAsync(address, version, Guid.NewGuid(), command, Start, Token);
        await Change(0, new Provision("News", "profile-v1", Daily));
        var root = (await b.ReadAsync(address, Token)).Root;
        await Change(1, new ConfirmRoot(root));
        await Change(2, new BeginPlanning());
        var earlierB = await Change(3, new ManualWake());
        var request = await b.ApplyAsync(address, earlierB.Version, Guid.NewGuid(), new ManualWake(), now, Token);
        var manual = new Wake(address, root, Assert.Single(request.Changes).Id, 1, request.Version, 0);
        Assert.NotEqual(scheduled.Root.ThreadId, manual.Root.ThreadId);

        var race = new ClaimRace();
        using var model = new ScriptedChatClient(Reply("independent account"));
        var registry = Registry(model);
        var account = Guid.NewGuid();
        ReservationTerms Scope(Wake wake) => TermsFor(wake) with
        {
            Account = account,
            Budget = new OccurrenceBudget(1, 100, 50, 900, 900)
        };
        async Task<Admission?> Compete(SqliteAgentStore store, Wake wake)
        {
            var participant = new SqliteAgentStore(new SqliteAgentStore(store, race), new LostAdmission());
            try { return await ReserveAsync(participant, wake, registry, Scope(wake), now); }
            catch (InvalidOperationException e) when (e.Message == "Conflicting reservation or unresolved account.")
            {
                return null;
            }
        }

        var results = await Task.WhenAll(Compete(first, scheduled), Compete(second, manual));
        var winner = Assert.Single(results, r => r != null)!;
        Assert.Null(winner.Execution);
        var (won, lost) = results[0] == null ? (manual, scheduled) : (scheduled, manual);
        var reopened = await Open();
        using (var db = reopened.OpenContext())
        {
            var row = Assert.Single(await db.ScheduleReservations.ToListAsync(Token));
            Assert.Equal((won.Occurrence, account, "Reserved", 900L), (row.Occurrence, row.Account, row.State, row.Reserved));
            Assert.Equal(row.Run, winner.Receipt.RunId);
            Assert.Equal(row.Run, Assert.Single(await db.Runs.ToListAsync(Token)).Id);
            Assert.Equal(won.Occurrence, Assert.Single(await db.ScheduleChanges
                .Where(c => c.AdmittedOccurrence != null).ToListAsync(Token)).AdmittedOccurrence);
        }

        async Task StillHeld(SqliteAgentStore store, Wake candidate)
        {
            var denial = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReserveAsync(store, candidate, registry, Scope(candidate), now));
            Assert.Equal("Conflicting reservation or unresolved account.", denial.Message);
            Assert.Empty((await store.ReadAsync(lost.Root.ThreadId, Token)).Runs);
        }
        await StillHeld(reopened, lost);
        var older = lost == scheduled ? earlierA.Occurrence : Assert.Single(earlierB.Changes).Id;
        await StillHeld(reopened, lost with { Occurrence = older });
        // Restore a consistent snapshot containing the hold. A pre-claim
        // backup cannot prove the absence of a later effect.
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var restored = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
            using (var source = reopened.OpenContext())
            using (var destination = restored.OpenContext())
            {
                await source.Database.OpenConnectionAsync(Token);
                ((Microsoft.Data.Sqlite.SqliteConnection)source.Database.GetDbConnection())
                    .BackupDatabase((Microsoft.Data.Sqlite.SqliteConnection)destination.Database.GetDbConnection());
            }
            await StillHeld(await SqliteAgentStore.OpenExistingAsync(folder.FullName, Token), lost);
        }
        finally { folder.Delete(true); }
        Assert.Empty(model.Requests);

        var other = TermsFor(lost);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(reopened, lost, registry,
            other with { Address = new(Guid.NewGuid(), lost.Address.Schedule) }, now));
        var isolated = await ReserveAsync(reopened, lost, registry, other, now);
        Assert.Equal(RunStatus.Completed, isolated.Execution!.Run.Status);
        Assert.Single(model.Requests);
    }
}
