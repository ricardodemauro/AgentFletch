using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

// Build the actual provider model without a connection or any runtime registration.
public sealed class ConversationSchemaTests
{
    private sealed class Probe() : ConversationModel(new DbContextOptionsBuilder<Probe>().UseNpgsql().Options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
            => configuration.Properties<DateTimeOffset>().HaveConversion<UtcTicks>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            ConfigureConversations(model);
            model.Entity<RunRow>().HasIndex(r => r.ThreadId).IsUnique().HasFilter($"\"Status\" = {(int)RunStatus.Running}");
            model.Entity<InputRow>().ToTable(t =>
            {
                t.HasCheckConstraint("CK_Input_Position", "\"Position\" >= 0");
                t.HasCheckConstraint("CK_Input_Kind", "\"Kind\" IN (0,1)");
                t.HasCheckConstraint("CK_Input_State", "\"State\" IN ('Pending','Claimed','Cleared')");
            });
        }
    }

    private sealed class UtcTicks() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
        instant => instant.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    [Fact]
    public void ClaimAndQueueModelPreservesRevisionOrderAndTickPrecision()
    {
        using var db = new Probe();
        var sql = db.Database.GenerateCreateScript();
        Assert.Contains($"CREATE UNIQUE INDEX \"IX_Runs_ThreadId\" ON \"Runs\" (\"ThreadId\") WHERE \"Status\" = {(int)RunStatus.Running}", sql);
        Assert.Contains("CHECK (\"State\" IN ('Pending','Claimed','Cleared'))", sql);
        Assert.Contains("\"StartedUtc\" bigint NOT NULL", sql);
        var thread = db.Model.FindEntityType(typeof(ThreadRow))!;
        Assert.True(thread.FindProperty(nameof(ThreadRow.ActiveRunId))!.IsConcurrencyToken);
        Assert.True(thread.FindProperty(nameof(ThreadRow.Revision))!.IsConcurrencyToken);
        var update = thread.FindProperty(nameof(ThreadRow.UpdatedUtc))!.GetTypeMapping().Converter!;
        var instant = DateTimeOffset.UnixEpoch.AddTicks(1);
        Assert.Equal(instant, update.ConvertFromProvider(update.ConvertToProvider(instant)));
        Assert.Equal(instant.UtcTicks, update.ConvertToProvider(instant));
    }
}
