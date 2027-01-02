using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

// Offline accounting input, never an authorization. Account remains stable across
// grant rotations. Binding identifies the approved agent/model/rate configuration.
internal sealed record ReservationTerms(Guid Grant, Guid Account, Guid Binding, ScheduleAddress Address,
    ScheduleRoot Root, long Revision, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Expires,
    OccurrenceBudget Budget)
{
    internal string Fingerprint => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this)));
}

internal sealed record Debit(int Input, int Output, long MicroUsd);

internal sealed record ReservationKey(ReservationTerms Terms, Guid Occurrence, Guid Run)
{
    private void RequireMatch(ReservationRow row)
    {
        if (row.Occurrence != Occurrence || row.Run != Run || row.Grant != Terms.Grant ||
            row.Account != Terms.Account || row.Schedule != Terms.Address.Schedule || row.Terms != Terms.Fingerprint)
            throw new InvalidOperationException("Reservation identity mismatch.");
    }

    // Stage only with the new admission. The caller owns SaveChanges and commit.
    // An existing reservation can only be observed, never acquired again.
    internal async Task StageAsync(ConversationDb db, long? estimate, CancellationToken token)
    {
        if (db.Database.CurrentTransaction == null || Terms.Grant == Guid.Empty ||
            Terms.Account == Guid.Empty || Terms.Binding == Guid.Empty || Run == Guid.Empty ||
            Occurrence == Guid.Empty || db.ScheduleReservations.Local.Count != 0)
            throw new InvalidOperationException("Invalid reservation transaction or scope.");

        var root = db.Schedules.Local.Single(s => s.Id == Terms.Address.Schedule);
        var slot = db.Occurrences.Local.Single(s => s.Id == Occurrence);
        var change = db.ScheduleChanges.Local.Single(c => c.AdmittedOccurrence == Occurrence);
        var run = db.Runs.Local.Single(r => r.Id == Run);
        var receipt = JsonSerializer.Deserialize<ScheduleReceipt>(change.Receipt);
        var now = change.Recorded;
        if (db.Entry(run).State != EntityState.Added || run.ThreadId != root.ThreadId ||
            run.Status != RunStatus.Running || run.StartedUtc != now ||
            db.Entry(change).State != EntityState.Added || change.Schedule != root.Id ||
            change.Version != root.Version || change.Revision != Terms.Revision || change.RunId != Run ||
            receipt is not { Action: "Admit", Permit: null } || receipt.RunId != Run ||
            receipt.Revision != Terms.Revision || receipt.Version != change.Version || receipt.Recorded != now ||
            receipt.Changes is not [{ State: SlotState.Admitted } admitted] || admitted.Id != Occurrence ||
            admitted.Revision != Terms.Revision || admitted.Resolved != slot.Resolved ||
            root.Owner != Terms.Address.Owner || root.Revision != Terms.Revision || root.State != "Planning" ||
            Terms.Root != new ScheduleRoot(root.ThreadId, root.Agent, root.Binding) ||
            slot.Schedule != root.Id || slot.Revision != Terms.Revision || slot.State != "Admitted" ||
            db.Entry(slot).Property(s => s.State).OriginalValue is not ("Waiting" or "Manual") ||
            slot.Resolved < Terms.Start || slot.Resolved > now || now >= Terms.End || now >= Terms.Expires)
            throw new InvalidOperationException("Ineligible reservation.");

        var rows = db.ScheduleReservations.AsNoTracking();
        var previous = await rows.Where(r => r.Grant == Terms.Grant)
            .OrderByDescending(r => r.Ordinal).FirstOrDefaultAsync(token);
        var fingerprint = Terms.Fingerprint;
        if (previous != null && previous.Terms != fingerprint ||
            await rows.AnyAsync(r => r.Occurrence == Occurrence || r.Run == Run ||
                r.Account == Terms.Account && r.State != "Settled" && r.State != "Unsent", token))
            throw new InvalidOperationException("Conflicting reservation or unresolved account.");

        var quote = Terms.Budget.Quote(previous?.Ordinal ?? 0, estimate)
            ?? throw new InvalidOperationException("Budget unavailable.");
        db.ScheduleReservations.Add(new ReservationRow
        {
            Schedule = root.Id,
            Version = change.Version,
            Occurrence = Occurrence,
            Run = Run,
            Grant = Terms.Grant,
            Account = Terms.Account,
            Terms = fingerprint,
            Ordinal = quote.Requests,
            Estimate = estimate!.Value,
            Reserved = Terms.Budget.ReserveMicroUsd
        });
    }

    internal async Task<ReservationRow> ObserveAsync(ConversationDb db, CancellationToken token)
    {
        var row = await db.ScheduleReservations.AsNoTracking().SingleAsync(r => r.Occurrence == Occurrence, token);
        RequireMatch(row);
        return row;
    }

    // Accounting transitions only. No polling or replay from a persisted state.
    internal Task MarkAsync(SqliteAgentStore store, TimeProvider clock, CancellationToken token) =>
        ChangeAsync(store, "Marked", clock, null, token);

    internal Task CancelUnsentAsync(SqliteAgentStore store, CancellationToken token) =>
        ChangeAsync(store, "Unsent", default, null, token);

    internal Task<bool> SettleAsync(SqliteAgentStore store, Debit? observed, CancellationToken token) =>
        ChangeAsync(store, "Settled", default, observed, token);

    private async Task<bool> ChangeAsync(SqliteAgentStore store, string next, TimeProvider? clock,
        Debit? observed, CancellationToken token)
    {
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        var row = await db.ScheduleReservations.SingleAsync(r => r.Occurrence == Occurrence, token);
        RequireMatch(row);
        if (next == "Settled")
        {
            if (row.State == "Settled" && observed == new Debit(row.Input!.Value, row.Output!.Value, row.Debit!.Value))
                return true;
            if (row.State != "Marked") throw new InvalidOperationException("No pending dispatch.");
            if (observed is { Input: >= 0, Output: >= 0, MicroUsd: >= 0 } &&
                observed.Input <= Terms.Budget.InputTokens && observed.Output <= Terms.Budget.OutputTokens &&
                observed.MicroUsd <= row.Reserved)
            {
                row.Input = observed.Input;
                row.Output = observed.Output;
                row.Debit = observed.MicroUsd;
            }
            else next = "Uncertain";
        }
        else
        {
            if (row.State != "Reserved") throw new InvalidOperationException("Reservation already consumed.");
            if (next == "Marked")
            {
                var change = await db.ScheduleChanges.SingleAsync(c => c.Schedule == row.Schedule && c.Version == row.Version, token);
                if (!store.OwnsRun(Run) ||
                    !await db.Threads.AnyAsync(t => t.Id == Terms.Root.ThreadId && t.ActiveRunId == Run, token) ||
                    !await db.Runs.AnyAsync(r => r.Id == Run && r.ThreadId == Terms.Root.ThreadId && r.Status == RunStatus.Running, token) ||
                    !await db.Schedules.AnyAsync(s => s.Id == row.Schedule && s.Revision == Terms.Revision &&
                        s.Owner == Terms.Address.Owner && s.State != "Archived", token) ||
                    await db.ScheduleTimeouts.AnyAsync(t => t.RunId == Run, token))
                    throw new InvalidOperationException("Inactive reservation.");
                // Sample after acquiring the SQLite writer lock, not before a potentially long wait.
                var now = (clock ?? throw new InvalidOperationException()).GetUtcNow();
                if (now < change.Recorded || now >= Terms.End || now >= Terms.Expires ||
                    JsonSerializer.Deserialize<ScheduleReceipt>(change.Receipt)?.EffectiveDeadline is not { } limit || now >= limit)
                    throw new InvalidOperationException("Expired reservation.");
            }
        }
        row.State = next;
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return next != "Uncertain";
    }
}
