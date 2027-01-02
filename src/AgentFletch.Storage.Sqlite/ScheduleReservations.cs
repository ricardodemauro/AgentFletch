using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    internal bool OwnsRun(Guid run) => _owners.ContainsKey(run);
}

internal sealed partial class ConversationDb
{
    internal DbSet<ReservationRow> ScheduleReservations => Set<ReservationRow>();

    private static void ConfigureReservations(ModelBuilder model)
    {
        var row = model.Entity<ReservationRow>();
        row.HasKey(r => r.Occurrence);
        row.HasOne<ScheduleChangeRow>().WithOne().HasForeignKey<ReservationRow>(r => new { r.Schedule, r.Version })
            .OnDelete(DeleteBehavior.Restrict);
        row.HasIndex(r => r.Run).IsUnique();
        row.HasIndex(r => new { r.Grant, r.Ordinal }).IsUnique();
        row.HasIndex(r => r.Account).IsUnique().HasFilter("State IN ('Reserved','Marked','Uncertain')");
        row.Property(r => r.State).IsConcurrencyToken();
        row.ToTable("ScheduleReservations", table => table.HasCheckConstraint("CK_Reservation",
            "Ordinal > 0 AND Estimate >= 0 AND Reserved >= Estimate AND " +
            "((State IN ('Reserved','Marked','Uncertain','Unsent') AND Input IS NULL AND Output IS NULL AND Debit IS NULL) OR " +
            "(State = 'Settled' AND Input IS NOT NULL AND Output IS NOT NULL AND Debit IS NOT NULL AND " +
            "Input >= 0 AND Output >= 0 AND Debit >= 0 AND Debit <= Reserved))"));
    }
}

internal sealed class ReservationRow
{
    public Guid Occurrence { get; init; }
    public Guid Schedule { get; init; }
    public long Version { get; init; }
    public Guid Run { get; init; }
    public Guid Grant { get; init; }
    public Guid Account { get; init; }
    public required string Terms { get; init; }
    public int Ordinal { get; init; }
    public long Estimate { get; init; }
    public long Reserved { get; init; }
    public string State { get; set; } = "Reserved";
    public int? Input { get; set; }
    public int? Output { get; set; }
    public long? Debit { get; set; }
}
