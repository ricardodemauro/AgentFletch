using System.Text;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentFletch.PostgreSqlTests;

internal sealed class Probe(string? connection = null) : ConversationModel(new DbContextOptionsBuilder<Probe>().UseNpgsql(connection, options => options.MigrationsHistoryTable("Migrations", "af")).Options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
        => configuration.Properties<DateTimeOffset>().HaveConversion<UtcTicks>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("af");
        ConfigureConversations(model);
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
