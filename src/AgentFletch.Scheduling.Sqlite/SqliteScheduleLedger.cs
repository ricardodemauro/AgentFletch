using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

public sealed partial class SqliteScheduleLedger(SqliteAgentStore store) : IScheduleLedger
{
    public async Task<bool> HasSchedulesAsync(CancellationToken token = default)
    {
        using var db = store.OpenContext();
        return await db.Schedules.AnyAsync(token);
    }

    internal async IAsyncEnumerable<ScheduleSnapshot> LocalPlans(Guid owner)
    {
        for (var offset = 0; ; offset += 100)
        {
            var page = await ListAsync(owner, offset, 100);
            foreach (var row in page)
            {
                var plan = await ReadAsync(new(owner, row.Id));
                if (plan.Root.Binding == ScriptPermit.Profile) yield return plan;
            }
            if (page.Count < 100) yield break;
        }
    }

    public sealed record ScheduleIndex(Guid Id, Guid? LastRun);
    public async Task<IReadOnlyList<ScheduleIndex>> ListAsync(Guid owner, int offset, int limit, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = store.OpenContext();
        return await db.Schedules.AsNoTracking().Where(s => s.Owner == owner)
            .OrderBy(s => s.Id).Skip(offset).Take(limit)
            .Select(s => new ScheduleIndex(s.Id, db.ScheduleChanges
                .Where(c => c.Schedule == s.Id && c.RunId != null)
                .OrderByDescending(c => c.Version).Select(c => c.RunId).FirstOrDefault())).ToListAsync(token);
    }

    private static async Task<ScheduleRow> Owned(ConversationDb db, ScheduleAddress address, CancellationToken token) =>
        await db.Schedules.SingleOrDefaultAsync(x => x.Id == address.Schedule && x.Owner == address.Owner, token)
            ?? throw new KeyNotFoundException();

    private static async Task<ScheduleDefinition> Definition(ConversationDb db, Guid id, long revision, CancellationToken token)
    {
        var item = await db.ScheduleRevisions.FindAsync([id, revision], token) ?? throw new KeyNotFoundException();
        return JsonSerializer.Deserialize<ScheduleDefinition>(item.Definition) ?? throw new InvalidDataException();
    }

    public async Task<ScheduleDefinition> RevisionAsync(ScheduleAddress address, long revision, CancellationToken token = default)
    {
        using var db = store.OpenContext();
        var row = await Owned(db, address, token);
        return await Definition(db, row.Id, revision, token);
    }

    public async Task<ScheduleSnapshot> ReadAsync(ScheduleAddress address, CancellationToken token = default)
    {
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        var row = await Owned(db, address, token);
        var definition = await Definition(db, row.Id, row.Revision, token);
        var next = await Current(db, row.Id, "Planned", token);
        var waiting = await Current(db, row.Id, "Waiting", token);
        var manual = row.Binding == ScriptPermit.Profile ? await Current(db, row.Id, "Manual", token) : null;
        var last = await db.ScheduleChanges.FindAsync([row.Id, row.Version], token) ?? throw new InvalidDataException();
        return new(address, new(row.ThreadId, row.Agent, row.Binding), Enum.Parse<ScheduleState>(row.State),
            row.Version, row.Revision, definition, row.Cursor, row.Generation,
            next == null ? null : Snapshot(next), waiting == null ? null : Snapshot(waiting), Receipt(last).Permit, manual == null ? null : Snapshot(manual));
    }

    private static ScheduleSlot Snapshot(OccurrenceRow item) => new(item.Id, item.Slot, item.Revision,
        Enum.Parse<SlotState>(item.State), item.Resolved, item.Intended, Enum.Parse<Adjustment>(item.Adjustment));

    private static Task<OccurrenceRow?> Current(ConversationDb db, Guid schedule, string state, CancellationToken token) =>
        db.Occurrences.SingleOrDefaultAsync(x => x.Schedule == schedule && x.State == state, token);

    private static ScheduleReceipt Receipt(ScheduleChangeRow item) =>
        JsonSerializer.Deserialize<ScheduleReceipt>(item.Receipt) ?? throw new InvalidDataException();

    public async Task<IReadOnlyList<ScheduleReceipt>> HistoryAsync(ScheduleAddress address, long afterVersion,
        int limit, CancellationToken token = default)
    {
        if (limit is < 1 or > 100 || afterVersion < 0) throw new ArgumentOutOfRangeException();
        using var db = store.OpenContext();
        var row = await Owned(db, address, token);
        var changes = await db.ScheduleChanges.AsNoTracking().Where(x => x.Schedule == row.Id && x.Version > afterVersion)
            .OrderBy(x => x.Version).Take(limit).ToListAsync(token);
        return changes.Select(Receipt).ToArray();
    }

    public Task<ScheduleReceipt> ApplyAsync(ScheduleAddress address, long expectedVersion, Guid operation,
        ScheduleCommand command, DateTimeOffset now, CancellationToken token = default) =>
        ApplyCheckedAsync(address, expectedVersion, operation, command, now, token, null);

    internal async Task<ScheduleReceipt> ApplyCheckedAsync(ScheduleAddress address, long expectedVersion, Guid operation,
        ScheduleCommand command, DateTimeOffset now, CancellationToken token, Action? check)
    {
        if (address.Owner == Guid.Empty || address.Schedule == Guid.Empty || operation == Guid.Empty)
            throw new ArgumentException("Owner, schedule and operation IDs required.");
        ArgumentNullException.ThrowIfNull(command);
        if (command is Provision createRequest)
        {
            CheckText(createRequest.Agent, 256);
            CheckText(createRequest.Binding, 256);
            CheckDefinition(createRequest.Definition);
        }
        else if (command is EditSchedule editRequest)
            CheckDefinition(editRequest.Definition);
        else if (command is ConfirmRoot confirm)
        {
            ArgumentNullException.ThrowIfNull(confirm.Published);
            CheckText(confirm.Published.Agent, 256);
            CheckText(confirm.Published.Binding, 256);
        }
        else if (command is not (AdvancePlan or ArchiveSchedule or RetirePendingScript or ApproveScript or RevokeScript or ManualWake or BeginPlanning or PausePlanning))
            throw new ArgumentException("Unknown schedule operation.");
        var action = command.GetType().Name;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { address, expectedVersion, action, payload = (object)command })));
        now = now.ToUniversalTime();
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        check?.Invoke();
        var row = await db.Schedules.SingleOrDefaultAsync(x => x.Id == address.Schedule, token);
        ScriptPermit? permit = null;
        if (row != null)
        {
            if (row.Owner != address.Owner) throw new KeyNotFoundException();
            var prior = await db.ScheduleChanges.SingleOrDefaultAsync(x => x.Schedule == row.Id && x.Operation == operation, token);
            if (prior != null)
                return prior.Digest == digest ? Receipt(prior) : throw new InvalidOperationException("Conflicting operation.");
            var last = await db.ScheduleChanges.FindAsync([row.Id, row.Version], token) ?? throw new InvalidDataException();
            permit = Receipt(last).Permit;
            if (row.Version != expectedVersion || row.State == "Archived" || command is Provision ||
                now < last.Recorded)
                throw new InvalidOperationException("Stale or inactive schedule.");
        }
        else
        {
            if (command is not Provision create || expectedVersion != 0) throw new KeyNotFoundException();
            row = new ScheduleRow
            {
                Id = address.Schedule,
                Owner = address.Owner,
                Agent = create.Agent,
                Binding = create.Binding,
                ThreadId = Guid.NewGuid(),
                State = "Pending",
                Cursor = now
            };
            db.Threads.Add(new ThreadRow { Id = row.ThreadId, AgentId = row.Agent, CreatedUtc = now, UpdatedUtc = now });
            db.Schedules.Add(row);
        }

        var change = new ScheduleTransition(db, row, now, token);
        var receipt = await change.Apply(command, operation, permit);
        db.ScheduleChanges.Add(new ScheduleChangeRow
        {
            Schedule = row.Id,
            Version = row.Version,
            Revision = row.Revision,
            Operation = operation,
            Digest = digest,
            Recorded = now,
            TimerGeneration = receipt.TimerGeneration,
            Receipt = JsonSerializer.Serialize(receipt)
        });
        await db.SaveChangesAsync(token);
        check?.Invoke();
        await tx.CommitAsync(token);
        return receipt;
    }

    private static void CheckDefinition(ScheduleDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        CheckText(definition.Title, 128);
        CheckText(definition.Instruction, 4000);
        if (definition.Cadence is not (Elapsed or Weekly) || definition.CatchUpMinutes is < 0 or > 1440 ||
            definition.TimeoutMinutes is < 1 or > 1440)
            throw new ArgumentException("Invalid recurrence or timing budget.");
        if (definition.Cadence is Weekly weekly)
        {
            CheckText(weekly.Zone, 128);
            if (weekly.Days.IsDefaultOrEmpty || weekly.Days.Length > 7)
                throw new ArgumentException("Invalid weekday count.");
        }
    }

    private static void CheckText(string value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(char.IsControl))
            throw new ArgumentException("Expected bounded plain text.");
        _ = new System.Text.UTF8Encoding(false, true).GetByteCount(value);
    }

    // All intermediate saves belong to ApplyAsync's transaction. Release a
    // filtered unique index position before assigning its successor.
    private sealed class ScheduleTransition(ConversationDb db, ScheduleRow row, DateTimeOffset now, CancellationToken token)
    {
        private readonly List<ScheduleSlot> _changes = [];
        private SkippedRange? _misses;
        private Guid? _replacement;

        public async Task<ScheduleReceipt> Apply(ScheduleCommand command, Guid operation, ScriptPermit? permit)
        {
            var next = await Current(db, row.Id, "Planned", token);
            var waiting = await Current(db, row.Id, "Waiting", token);
            var planning = row.State == "Planning";
            if (planning != (next != null) || (!planning && waiting != null))
                throw new InvalidDataException("Inconsistent plan.");
            var scripted = row.Binding == ScriptPermit.Profile;
            var address = new ScheduleAddress(row.Owner, row.Id);
            var root = new ScheduleRoot(row.ThreadId, row.Agent, row.Binding);
            if (scripted && command is (BeginPlanning or ManualWake) &&
                permit?.Matches(address, root, row.Revision, now) != true)
                throw new InvalidOperationException("Script approval required.");
            if (scripted && command is (PausePlanning or ArchiveSchedule or RevokeScript or EditSchedule or RetirePendingScript))
            {
                var pending = await Current(db, row.Id, "Manual", token);
                if (pending != null) Change(pending, "Skipped");
            }
            row.Version = checked(row.Version + 1);
            long? generation = null;
            switch (command)
            {
                case Provision create:
                    Revise(create.Definition);
                    break;
                case ConfirmRoot confirm when row.State == "Pending" &&
                    confirm.Published == new ScheduleRoot(row.ThreadId, row.Agent, row.Binding):
                    row.State = "Paused";
                    break;
                case RetirePendingScript when scripted && planning:
                    // On startup an abandoned manual request requires a new
                    // owner action. A due slot must still fit the offline window.
                    var window = (await Definition(db, row.Id, row.Revision, token)).CatchUpMinutes;
                    if (waiting != null && (window == 0 || now - waiting.Resolved > TimeSpan.FromMinutes(window)))
                        Change(waiting, "Skipped");
                    if (_changes.Count == 0) throw new InvalidOperationException("Nothing stale.");
                    break;
                case ApproveScript approve when scripted && row.State == "Paused" && permit == null &&
                    approve.Minutes is >= 1 and <= 1440:
                    var limits = await Definition(db, row.Id, row.Revision, token);
                    permit = new(operation, address, root, row.Revision, now, now.AddMinutes(approve.Minutes),
                        1, 0, Math.Min(2, limits.TimeoutMinutes));
                    break;
                case RevokeScript revoke when scripted && permit != null && permit.Id == revoke.Permit:
                    permit = null;
                    Retire(next, waiting);
                    row.State = "Paused";
                    break;
                case ManualWake when planning:
                    if (scripted && await Current(db, row.Id, "Manual", token) != null)
                        throw new InvalidOperationException("A manual request is pending.");
                    var manual = new OccurrenceRow
                    {
                        Schedule = row.Id,
                        Id = Guid.NewGuid(),
                        Slot = OccurrenceKey.Manual(row.Id, operation).Slot,
                        Revision = row.Revision,
                        Resolved = now,
                        State = "Manual",
                        Adjustment = nameof(Adjustment.None)
                    };
                    db.Occurrences.Add(manual);
                    _changes.Add(Snapshot(manual));
                    break;
                case AdvancePlan signal when planning && next!.Id == signal.PlannedId &&
                    signal.Generation == row.Generation && next.Resolved <= now:
                    var definition = await Definition(db, row.Id, row.Revision, token);
                    await Advance(definition, signal.Recovering, next, waiting);
                    break;
                case EditSchedule edit when row.State is "Paused" or "Planning":
                    Retire(next, waiting);
                    if (scripted && planning) throw new InvalidOperationException("Pause before editing.");
                    permit = null;
                    Revise(edit.Definition);
                    break;
                case BeginPlanning when row.State == "Paused":
                    row.State = "Planning";
                    break;
                case PausePlanning when planning:
                case ArchiveSchedule when row.State != "Pending":
                    Retire(next, waiting);
                    if (command is ArchiveSchedule) permit = null;
                    row.State = command is PausePlanning ? "Paused" : "Archived";
                    break;
                default:
                    throw new InvalidOperationException("Invalid schedule state, binding or timer fence.");
            }

            if (command is not (RetirePendingScript or ApproveScript or ManualWake or Provision or ConfirmRoot))
            {
                row.Cursor = now;
                generation = row.Generation = checked(row.Generation + 1);
                await db.SaveChangesAsync(token);
                next = null;
                if (row.State == "Planning")
                {
                    var current = await Definition(db, row.Id, row.Revision, token);
                    next = await Put(current.Cadence.Rule(row.Id).Preview(now)[0], "Planned");
                }
            }
            return new(operation, row.Version, row.Revision, command.GetType().Name, now,
                Enum.Parse<ScheduleState>(row.State), generation, next == null ? null : Snapshot(next),
                [.. _changes], _misses, _replacement, Permit: permit);
        }

        private void Revise(ScheduleDefinition definition)
        {
            _ = definition.Cadence.Rule(row.Id).Preview(now);
            row.Revision = checked(row.Revision + 1);
            db.ScheduleRevisions.Add(new ScheduleRevisionRow
            {
                Schedule = row.Id,
                Number = row.Revision,
                Effective = now,
                Definition = JsonSerializer.Serialize(definition)
            });
        }

        private void Retire(OccurrenceRow? next, OccurrenceRow? waiting)
        {
            if (waiting != null) Change(waiting, "Skipped");
            if (next == null) return;
            Change(next, "Skipped");
            if (next.Resolved < now) _misses = new(next.Revision, next.Resolved, now, IncludeEnd: true);
        }

        private async Task Advance(ScheduleDefinition definition, bool recovering, OccurrenceRow next, OccurrenceRow? waiting)
        {
            var rule = definition.Cadence.Rule(row.Id);
            var expected = rule.Preview(row.Cursor)[0];
            if (expected.Key.Slot != next.Slot || !expected.Resolved.EqualsExact(next.Resolved))
                throw new InvalidOperationException("Zone rules changed. Review the schedule.");
            var latest = rule.LatestMissed(row.Cursor, now, TimeSpan.MaxValue) ?? throw new InvalidDataException();
            var eligible = !recovering || (definition.CatchUpMinutes > 0 &&
                now - latest.Resolved <= TimeSpan.FromMinutes(definition.CatchUpMinutes));
            if (latest.Key.Slot != next.Slot)
            {
                _misses = new(next.Revision, next.Resolved, latest.Resolved, IncludeEnd: false);
                Change(next, "Skipped");
            }
            if (eligible && waiting != null) Change(waiting, "Superseded");
            await db.SaveChangesAsync(token);
            var due = await Put(latest, eligible ? "Waiting" : "Skipped");
            if (eligible && waiting != null) _replacement = due.Id;
        }

        private void Change(OccurrenceRow item, string state)
        {
            item.State = state;
            _changes.Add(Snapshot(item));
        }

        private async Task<OccurrenceRow> Put(PlannedSlot slot, string state)
        {
            var item = await db.Occurrences.SingleOrDefaultAsync(o => o.Schedule == row.Id && o.Slot == slot.Key.Slot, token);
            if (item == null)
            {
                item = new OccurrenceRow
                {
                    Id = Guid.NewGuid(),
                    Schedule = row.Id,
                    Slot = slot.Key.Slot,
                    State = state,
                    Adjustment = slot.Adjustment.ToString()
                };
                db.Occurrences.Add(item);
            }
            else if (item.State != "Planned" && !(item.State == "Skipped" && item.Resolved > now && state == "Planned"))
                throw new InvalidOperationException("Slot already accounted for.");
            item.Revision = row.Revision;
            item.Resolved = slot.Resolved;
            item.Intended = slot.Intended;
            item.Adjustment = slot.Adjustment.ToString();
            Change(item, state);
            return item;
        }
    }
}
