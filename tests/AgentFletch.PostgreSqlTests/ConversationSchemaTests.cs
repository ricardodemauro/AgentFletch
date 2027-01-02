using AgentFletch.IntegrationTests;
using AgentFletch.Storage.Sqlite;
using AgentFletch.PostgreSqlTests.Migrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

// No runtime registration. Only the disposable server harness supplies a socket.
public sealed class ConversationSchemaTests
{
    [Fact]
    public async Task ClaimAndQueueModelPreservesRevisionOrderAndTickPrecision()
    {
        using var db = new Probe();
        var sql = db.Database.GenerateCreateScript();
        Assert.Equal(Conversations.Sql.Trim(), sql.Trim(), ignoreLineEndingDifferences: true);
        var script = Bootstrap.Script(db);
        Assert.Contains(Conversations.Id, script);
        Assert.Contains("af.\"Migrations\"", script);
        Assert.Contains($"CREATE UNIQUE INDEX \"IX_Runs_ThreadId\" ON af.\"Runs\" (\"ThreadId\") WHERE \"Status\" = {(int)RunStatus.Running}", sql);
        Assert.Contains("CHECK (\"State\" IN ('Pending','Claimed','Cleared'))", sql);
        Assert.Contains("\"StartedUtc\" bigint NOT NULL", sql);
        var thread = db.Model.FindEntityType(typeof(ThreadRow))!;
        Assert.True(thread.FindProperty(nameof(ThreadRow.ActiveRunId))!.IsConcurrencyToken);
        Assert.True(thread.FindProperty(nameof(ThreadRow.Revision))!.IsConcurrencyToken);
        var update = thread.FindProperty(nameof(ThreadRow.UpdatedUtc))!.GetTypeMapping().Converter!;
        var instant = DateTimeOffset.UnixEpoch.AddTicks(1);
        Assert.Equal(instant, update.ConvertFromProvider(update.ConvertToProvider(instant)));
        Assert.Equal(instant.UtcTicks, update.ConvertToProvider(instant));
        Assert.Throws<InvalidDataException>(() => update.ConvertToProvider(instant.ToOffset(TimeSpan.FromHours(1))));
        var payload = new Payload();
        Assert.Throws<System.Text.EncoderFallbackException>(() => payload.ConvertToProvider("\ud800"));
        Assert.Throws<System.Text.DecoderFallbackException>(() => payload.ConvertFromProvider(new byte[] { 0xff }));

        if (Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_CLUSTER") is { } root)
        {
            var cluster = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_SYSTEM") ?? "";
            var store = new Bootstrap(root, cluster);
            var mode = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_MODE");
            if (mode == "reopen")
            {
                var expected = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "";
                await using var reopened = await store.OpenAsync(expected);
                var run = await reopened.Runs.SingleAsync(r => r.Status == RunStatus.Running, TestContext.Current.CancellationToken);
                var saved = await reopened.Threads.SingleAsync(t => t.Id == run.ThreadId, TestContext.Current.CancellationToken);
                Assert.Equal(run.Id, saved.ActiveRunId);
                Assert.Equal(instant, run.StartedUtc);
                await ConversationValues.VerifyAsync(reopened);
                await CheckDrift(store, expected);
                return;
            }

            Assert.Equal("provision", mode);
            var wrong = new Bootstrap(root, "1");
            await Assert.ThrowsAsync<InvalidDataException>(() => wrong.ProvisionAsync());
            var stamp = await store.ProvisionAsync();
            await using (var file = new FileStream(Path.Join(root, "stamp"), FileMode.CreateNew))
                await file.WriteAsync(System.Text.Encoding.ASCII.GetBytes(stamp), TestContext.Current.CancellationToken);
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => store.ProvisionAsync());
            Assert.Equal(PostgresErrorCodes.DuplicateSchema, duplicate.SqlState);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync("wrong"));
            await Assert.ThrowsAsync<InvalidDataException>(() => wrong.OpenAsync(stamp));
            await ExerciseServer(store, stamp, instant);
        }
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("Host=server;SSL Mode=Disable")]
    [InlineData("/tmp/agentfletch-pg.1234567890/../other")]
    [InlineData("/tmp/agentfletch-pg.1234567890,other")]
    public void NoNetworkOrFallback(string host) =>
        Assert.Throws<InvalidDataException>(() => new Bootstrap(host, "1").Connection(false));

    private static async Task CheckDrift(Bootstrap store, string stamp)
    {
        await using var app = await store.OpenAsync(stamp);
        var denial = await Assert.ThrowsAsync<PostgresException>(() =>
            app.Database.ExecuteSqlRawAsync("DELETE FROM af.\"Migrations\""));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denial.SqlState);
        await using var owner = await store.ConnectAsync(true);
        await using (var transaction = await owner.Database.BeginTransactionAsync())
        {
            await owner.Database.ExecuteSqlRawAsync("DELETE FROM af.\"Migrations\"");
            await Assert.ThrowsAsync<InvalidDataException>(() => Bootstrap.InspectAsync(owner));
            await transaction.RollbackAsync();
        }
        await owner.Database.ExecuteSqlRawAsync("DROP INDEX af.\"IX_Runs_ThreadId\"");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync(stamp));
    }

    private static async Task ExerciseServer(Bootstrap store, string stamp, DateTimeOffset instant)
    {
        await using var first = await store.OpenAsync(stamp);
        var thread = new ThreadRow { Id = Guid.NewGuid(), AgentId = "Synthetic", CreatedUtc = instant, UpdatedUtc = instant };
        first.Threads.Add(thread);
        await first.SaveChangesAsync();
        await using var second = await store.OpenAsync(stamp);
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
        await ConversationValues.SeedAsync(first);
    }
}
