using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

internal static class ScheduleHistory
{
    internal static void Configure(ModelBuilder model)
    {
        var root = model.Entity<ScheduleRow>();
        root.HasOne<ThreadRow>().WithOne().HasForeignKey<ScheduleRow>(r => r.ThreadId).OnDelete(DeleteBehavior.Restrict);
        root.HasIndex(r => new { r.Owner, r.Id });
        root.Property(r => r.Version).IsConcurrencyToken();

        var revision = model.Entity<ScheduleRevisionRow>();
        revision.HasKey(r => new { r.Schedule, r.Number });
        revision.HasOne<ScheduleRow>().WithMany().HasForeignKey(r => r.Schedule).OnDelete(DeleteBehavior.Restrict);
        var slot = model.Entity<OccurrenceRow>();
        slot.HasIndex(r => new { r.Schedule, r.Slot }).IsUnique();
        slot.HasOne<ScheduleRevisionRow>().WithMany().HasForeignKey(r => new { r.Schedule, r.Revision }).OnDelete(DeleteBehavior.Restrict);

        var change = model.Entity<ScheduleChangeRow>();
        change.HasKey(r => new { r.Schedule, r.Version });
        change.HasOne<OccurrenceRow>().WithOne().HasForeignKey<ScheduleChangeRow>(r => r.AdmittedOccurrence).OnDelete(DeleteBehavior.Restrict);
        change.HasOne<RunRow>().WithOne().HasForeignKey<ScheduleChangeRow>(r => r.RunId).OnDelete(DeleteBehavior.Restrict);
        change.HasIndex(r => new { r.Schedule, r.Operation }).IsUnique();
        change.HasIndex(r => new { r.Schedule, r.TimerGeneration }).IsUnique();
        change.HasOne<ScheduleRevisionRow>().WithMany().HasForeignKey(r => new { r.Schedule, r.Revision }).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ScheduleRow
{
    public Guid Id { get; init; }
    public Guid Owner { get; init; }
    public Guid ThreadId { get; init; }
    public required string Agent { get; init; }
    public required string Binding { get; init; }
    public required string State { get; set; }
    public long Revision { get; set; }
    public long Version { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset Cursor { get; set; }
}

internal sealed class ScheduleRevisionRow
{
    public Guid Schedule { get; init; }
    public long Number { get; init; }
    public DateTimeOffset Effective { get; init; }
    public required string Definition { get; init; }
}

internal sealed class OccurrenceRow
{
    public Guid Id { get; init; }
    public Guid Schedule { get; init; }
    public required string Slot { get; init; }
    public long Revision { get; set; }
    public required string State { get; set; }
    public DateTimeOffset Resolved { get; set; }
    public DateTime? Intended { get; set; }
    public required string Adjustment { get; set; }
}

// Append-only operation receipt and history. A non-null generation is also
// an outbox record: project the next slot, or remove the timer if absent.
internal sealed class ScheduleChangeRow
{
    public Guid Schedule { get; init; }
    public long Version { get; init; }
    public long Revision { get; init; }
    public Guid Operation { get; init; }
    public Guid? AdmittedOccurrence { get; init; }
    public Guid? RunId { get; init; }
    public required string Digest { get; init; }
    public long? TimerGeneration { get; init; }
    public DateTimeOffset Recorded { get; init; }
    public required string Receipt { get; init; }
}
