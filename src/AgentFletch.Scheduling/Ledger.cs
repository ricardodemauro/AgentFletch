using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace AgentFletch.Scheduling;

[JsonDerivedType(typeof(Elapsed), "elapsed")]
[JsonDerivedType(typeof(Weekly), "weekly")]
public abstract record Cadence
{
    public abstract Recurrence Rule(Guid schedule);
}

public sealed record Elapsed(DateTimeOffset Anchor, int Minutes) : Cadence
{
    public override Recurrence Rule(Guid schedule) => Recurrence.Every(schedule, Anchor, Minutes);
}

public sealed record Weekly(string Zone, TimeOnly Minute, ImmutableArray<DayOfWeek> Days,
    GapPolicy Gap, RepeatPolicy Repeat) : Cadence
{
    public override Recurrence Rule(Guid schedule) => Days.IsDefaultOrEmpty || Days.Length > 7 || Days.Distinct().Count() != Days.Length
        ? throw new ArgumentException("Choose unique weekdays.")
        : Recurrence.Weekly(schedule, Zone, Minute, Days, Gap, Repeat);
}

public sealed record ScheduleDefinition(string Title, string Instruction, Cadence Cadence,
    int CatchUpMinutes, int TimeoutMinutes = 20);

public readonly record struct ScheduleAddress(Guid Owner, Guid Schedule);
public sealed record ScheduleRoot(Guid ThreadId, string Agent, string Binding);
public enum ScheduleState { Pending, Paused, Planning, Archived }
public enum SlotState { Planned, Waiting, Manual, Skipped, Superseded, Admitted }
public sealed record ScheduleSlot(Guid Id, string Slot, long Revision, SlotState State,
    DateTimeOffset Resolved, DateTime? Intended, Adjustment Adjustment);
public sealed record ScheduleSnapshot(ScheduleAddress Address, ScheduleRoot Root, ScheduleState State,
    long Version, long Revision, ScheduleDefinition Definition, DateTimeOffset Cursor,
    long Generation, ScheduleSlot? Next, ScheduleSlot? Waiting);

/// <summary>Skipped slots of the indicated revision from From (inclusive) up to the stated boundary.</summary>
public sealed record SkippedRange(long Revision, DateTimeOffset From, DateTimeOffset Until, bool IncludeEnd);

/// <summary>Only non-null timer generations are outbox entries. Null Next removes the timer.
/// Changes retain the original plan across edits.</summary>
public sealed record ScheduleReceipt(Guid Operation, long Version, long Revision, string Action,
    DateTimeOffset Recorded, ScheduleState State, long? TimerGeneration, ScheduleSlot? Next,
    ImmutableArray<ScheduleSlot> Changes, SkippedRange? Misses, Guid? Replacement, Guid? RunId = null, DateTimeOffset? Deadline = null,
    DateTimeOffset? EffectiveDeadline = null);

public abstract record ScheduleCommand;
public sealed record Provision(string Agent, string Binding, ScheduleDefinition Definition) : ScheduleCommand;
public sealed record ConfirmRoot(ScheduleRoot Published) : ScheduleCommand;
public sealed record EditSchedule(ScheduleDefinition Definition) : ScheduleCommand;
public sealed record BeginPlanning : ScheduleCommand;
public sealed record PausePlanning : ScheduleCommand;
public sealed record ArchiveSchedule : ScheduleCommand;
public sealed record ManualWake : ScheduleCommand;
public sealed record AdvancePlan(long Generation, Guid PlannedId, bool Recovering) : ScheduleCommand;

/// <summary>Trusted application boundary. No action grants execution. Pass the original
/// version and operation ID on replay and the current host time on each attempt.</summary>
public interface IScheduleLedger
{
    Task<ScheduleReceipt> ApplyAsync(ScheduleAddress address, long expectedVersion, Guid operation,
        ScheduleCommand command, DateTimeOffset now, CancellationToken token = default);
    Task<ScheduleSnapshot> ReadAsync(ScheduleAddress address, CancellationToken token = default);
    Task<IReadOnlyList<ScheduleReceipt>> HistoryAsync(ScheduleAddress address, long afterVersion,
        int limit, CancellationToken token = default);
    Task<ScheduleDefinition> RevisionAsync(ScheduleAddress address, long revision, CancellationToken token = default);
}
