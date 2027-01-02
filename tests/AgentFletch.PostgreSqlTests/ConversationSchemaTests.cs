using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

// No runtime registration. Only the disposable server harness supplies a socket.
public sealed class ConversationSchemaTests
{
    private sealed class Probe(string? connection = null) : ConversationModel(new DbContextOptionsBuilder<Probe>().UseNpgsql(connection).Options)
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
    public async Task ClaimAndQueueModelPreservesRevisionOrderAndTickPrecision()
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

        if (Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_CLUSTER") is { } root)
            await ExerciseServer(root, sql, instant);
    }

    private static async Task ExerciseServer(string root, string sql, DateTimeOffset instant)
    {
        Assert.Matches(@"\A/tmp/agentfletch-pg\.[A-Za-z0-9]{10}\z", root);
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = root,
            Port = 55432,
            Database = "postgres",
            Username = Environment.UserName,
            Passfile = "/dev/null",
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 10
        }.ConnectionString;
        await using var first = new Probe(connection);
        await first.Database.OpenConnectionAsync();
        var actual = await first.Database.SqlQueryRaw<string>(
            "SELECT current_setting('data_directory') AS \"Value\" WHERE inet_server_addr() IS NULL").ToListAsync();
        Assert.Equal(root + "/data", Assert.Single(actual));
        await first.Database.ExecuteSqlRawAsync(sql);

        var thread = new ThreadRow { Id = Guid.NewGuid(), AgentId = "Synthetic", CreatedUtc = instant, UpdatedUtc = instant };
        first.Threads.Add(thread);
        await first.SaveChangesAsync();
        await using var second = new Probe(connection);
        var stale = await second.Threads.SingleAsync();
        Assert.Equal(instant, stale.CreatedUtc);
        RunRow Run(long position) => new()
        {
            Id = Guid.NewGuid(),
            ThreadId = thread.Id,
            Position = position,
            StartedUtc = instant,
            Status = RunStatus.Running,
            Input = "Synthetic"
        };
        var active = Run(0);
        first.Runs.Add(active);
        thread.ActiveRunId = active.Id;
        thread.Revision++;
        await first.SaveChangesAsync();

        stale.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        second.ChangeTracker.Clear();
        second.Runs.Add(Run(1));
        var conflict = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        var error = Assert.IsType<PostgresException>(conflict.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal("IX_Runs_ThreadId", error.ConstraintName);
        Assert.Equal(active.Id, (await second.Runs.AsNoTracking().SingleAsync()).Id);
    }
}
