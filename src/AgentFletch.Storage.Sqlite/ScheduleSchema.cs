using Microsoft.EntityFrameworkCore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentFletch.Scheduling.Sqlite")]

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    internal ConversationDb OpenContext() => new(_options);

    private static async Task RequireInteractiveAsync(ConversationDb db, Guid thread, CancellationToken token)
    {
        if (await db.Schedules.AnyAsync(s => s.ThreadId == thread, token))
            throw new InvalidOperationException("Dedicated schedule root.");
    }
}

internal sealed partial class ConversationDb
{
    internal DbSet<ScheduleRow> Schedules => Set<ScheduleRow>();
    internal DbSet<ScheduleRevisionRow> ScheduleRevisions => Set<ScheduleRevisionRow>();
    internal DbSet<OccurrenceRow> Occurrences => Set<OccurrenceRow>();
    internal DbSet<ScheduleChangeRow> ScheduleChanges => Set<ScheduleChangeRow>();

    internal DbSet<ScheduleTimeoutRow> ScheduleTimeouts => Set<ScheduleTimeoutRow>();

    private static void ConfigureSchedules(ModelBuilder model)
    {
        ConfigureReservations(model);
        var timeout = model.Entity<ScheduleTimeoutRow>();
        timeout.HasKey(t => t.RunId);
        timeout.HasOne<RunRow>().WithOne().HasForeignKey<ScheduleTimeoutRow>(t => t.RunId).OnDelete(DeleteBehavior.Restrict);

        ScheduleHistory.Configure(model);
        model.Entity<ScheduleRow>().ToTable("Schedules", t => t.HasCheckConstraint("CK_Schedule",
            "Version >= Revision AND Revision > 0 AND Generation >= 0 AND Generation <= Version AND State IN ('Pending','Paused','Planning','Archived')"));
        model.Entity<OccurrenceRow>().HasIndex(r => new { r.Schedule, r.State }).IsUnique().HasFilter("State IN ('Planned','Waiting')");
        model.Entity<OccurrenceRow>().ToTable("Occurrences", t => t.HasCheckConstraint("CK_Occurrence",
            "State IN ('Planned','Waiting','Manual','Skipped','Superseded','Admitted')"));
        model.Entity<ScheduleChangeRow>().ToTable("ScheduleChanges", t => t.HasCheckConstraint("CK_Admission",
            "(AdmittedOccurrence IS NULL) = (RunId IS NULL)"));
    }
}

internal sealed class ScheduleTimeoutRow
{
    public Guid RunId { get; init; }
}
