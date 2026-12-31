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
    long Generation, ScheduleSlot? Next, ScheduleSlot? Waiting, ScriptPermit? Permit = null, ScheduleSlot? Manual = null);

/// <summary>Skipped slots of the indicated revision from From (inclusive) up to the stated boundary.</summary>
public sealed record SkippedRange(long Revision, DateTimeOffset From, DateTimeOffset Until, bool IncludeEnd);

/// <summary>Only non-null timer generations are outbox entries. Null Next removes the timer.
/// Changes retain the original plan across edits.</summary>
public sealed record ScheduleReceipt(Guid Operation, long Version, long Revision, string Action,
    DateTimeOffset Recorded, ScheduleState State, long? TimerGeneration, ScheduleSlot? Next,
    ImmutableArray<ScheduleSlot> Changes, SkippedRange? Misses, Guid? Replacement, Guid? RunId = null, DateTimeOffset? Deadline = null,
    DateTimeOffset? EffectiveDeadline = null, ScriptPermit? Permit = null);

public abstract record ScheduleCommand;
public sealed record Provision(string Agent, string Binding, ScheduleDefinition Definition) : ScheduleCommand;
public sealed record ConfirmRoot(ScheduleRoot Published) : ScheduleCommand;
public sealed record EditSchedule(ScheduleDefinition Definition) : ScheduleCommand;
public sealed record BeginPlanning : ScheduleCommand;
public sealed record PausePlanning : ScheduleCommand;
public sealed record ArchiveSchedule : ScheduleCommand;
public sealed record ManualWake : ScheduleCommand;
public sealed record AdvancePlan(long Generation, Guid PlannedId, bool Recovering) : ScheduleCommand;

/// <summary>Trusted application boundary. Only explicit approval grants scripted authority. Pass the original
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

// Versioned, tool-free script only. The immutable approval receipt is
// independent of the interactive session. Issuance never resumes a plan.
public sealed record RetirePendingScript : ScheduleCommand;
public sealed record ApproveScript(int Minutes) : ScheduleCommand;
public sealed record RevokeScript(Guid Permit) : ScheduleCommand;
public sealed record ScriptPermit(Guid Id, ScheduleAddress Address, ScheduleRoot Root, long Revision,
    DateTimeOffset Issued, DateTimeOffset Expires, int ModelCalls, int ToolCalls, int TimeoutMinutes)
{
    public const string Profile = "local-script-v2";
    public const int RunLimit = 3;
    public int Reserved { get; init; }

    public ScriptPermit Reserve() => Reserved is >= 0 and < RunLimit
        ? this with { Reserved = Reserved + 1 } : throw new InvalidOperationException("Grant exhausted.");
    public bool Matches(ScheduleAddress address, ScheduleRoot root, long revision, DateTimeOffset now) =>
        Address == address && Root == root && root.Binding == Profile && Revision == revision &&
        Reserved is >= 0 and < RunLimit && ModelCalls == 1 && ToolCalls == 0 && Issued <= now && now < Expires;
}
