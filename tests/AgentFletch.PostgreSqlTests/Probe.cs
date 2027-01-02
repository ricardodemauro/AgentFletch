using System.Text;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentFletch.PostgreSqlTests;

internal sealed class Probe(string? connection = null) : ConversationModel(new DbContextOptionsBuilder<Probe>().UseNpgsql(connection, options => options.MigrationsHistoryTable("Migrations", "af")).Options)
{
    public DbSet<ScheduleRow> Schedules => Set<ScheduleRow>();
    public DbSet<ScheduleRevisionRow> ScheduleRevisions => Set<ScheduleRevisionRow>();
    public DbSet<ScheduleChangeRow> ScheduleChanges => Set<ScheduleChangeRow>();
    public DbSet<OccurrenceRow> Occurrences => Set<OccurrenceRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
        => configuration.Properties<DateTimeOffset>().HaveConversion<UtcTicks>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("af");
        ConfigureConversations(model);
        ScheduleHistory.Configure(model);
        OwnershipMapping.Configure(model);
        DeliveryMapping.Configure(model);
        RevisionLedger.ConfigureRevisions(model);
        var journal = model.Entity<OwnerEntry>();
        journal.ToTable("OwnerJournal", t => t.HasCheckConstraint("CK_Sequence", "\"Sequence\" > 0"));
        journal.HasKey(e => e.Sequence);
        journal.Property(e => e.Sequence).ValueGeneratedNever();
        journal.HasIndex(e => e.Nonce).IsUnique();
        model.Entity<ScheduleRow>().ToTable("Schedules", t => t.HasCheckConstraint("CK_Schedule",
            "\"Version\" >= \"Revision\" AND \"Revision\" > 0 AND \"Generation\" >= 0 AND \"Generation\" <= \"Version\" AND \"State\" IN ('Pending','Paused','Planning','Archived')"));
        model.Entity<OccurrenceRow>().HasIndex(r => new { r.Schedule, r.State }).IsUnique().HasFilter("\"State\" IN ('Planned','Waiting')");
        model.Entity<OccurrenceRow>().ToTable("Occurrences", t => t.HasCheckConstraint("CK_Occurrence",
            "\"State\" IN ('Planned','Waiting','Manual','Skipped','Superseded','Admitted')"));
        model.Entity<ScheduleChangeRow>().ToTable("ScheduleChanges", t => t.HasCheckConstraint("CK_Admission",
            "(\"AdmittedOccurrence\" IS NULL) = (\"RunId\" IS NULL)"));
        model.Entity<OccurrenceRow>().Property(o => o.Intended).HasConversion(
            time => time!.Value.Ticks, ticks => new DateTime(ticks, DateTimeKind.Unspecified));
        model.Entity<ScheduleChangeRow>().Property(c => c.Receipt).HasConversion<Payload>();
        model.Entity<ScheduleRevisionRow>().Property(r => r.Definition).HasConversion<Payload>();
        model.Entity<RunRow>().Property(r => r.Input).HasConversion<Payload>();
        model.Entity<MessageRow>().Property(r => r.Content).HasConversion<Payload>();
        model.Entity<InputRow>().Property(r => r.Text).HasConversion<Payload>();
        model.Entity<InvocationRow>().Property(r => r.Arguments).HasConversion<Payload>();
        model.Entity<InvocationRow>().Property(r => r.Result).HasConversion<Payload>();
        model.Entity<RunRow>().HasIndex(r => r.ThreadId).IsUnique().HasFilter($"\"Status\" = {(int)RunStatus.Running}");
        model.Entity<InputRow>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Input_Position", "\"Position\" >= 0");
            t.HasCheckConstraint("CK_Input_Kind", "\"Kind\" IN (0,1)");
            t.HasCheckConstraint("CK_Input_State", "\"State\" IN ('Pending','Claimed','Cleared')");
        });
    }
}

internal sealed class UtcTicks() : ValueConverter<DateTimeOffset, long>(
    instant => RequireUtc(instant), ticks => new DateTimeOffset(ticks, TimeSpan.Zero))
{
    private static long RequireUtc(DateTimeOffset instant) => instant.Offset == TimeSpan.Zero
        ? instant.UtcTicks : throw new InvalidDataException("Expected UTC.");
}

// Preserve opaque JSON formatting and text, including embedded NULs.
internal sealed class Payload() : ValueConverter<string, byte[]>(
    text => Strict.GetBytes(text), bytes => Strict.GetString(bytes))
{
    private static readonly UTF8Encoding Strict = new(false, true);
}
