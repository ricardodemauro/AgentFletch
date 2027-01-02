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
        static IEnumerable<string> Commands(string ddl) =>
            ddl.ReplaceLineEndings("\n").Trim().Split("\n\n\n").Order(StringComparer.Ordinal);
        Assert.Equal(Commands(Conversations.Sql).Concat(Commands(History.Sql)).Concat(Commands(Ownership.Sql)).Concat(Commands(Revisions.Sql)).Concat(Commands(Owners.Sql)).Concat(Commands(Delivery.Sql)).Order(StringComparer.Ordinal), Commands(sql));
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
            if (mode is "seed-deliveries" or "read-deliveries")
            {
                await DeliveryProjection.ExerciseAsync(store, root, mode == "seed-deliveries",
                    Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "");
                return;
            }
            if (mode is "prepare" or "reject" or "confirm" or "absent" or "proof")
            {
                await QueueOutcome.CheckAsync(store, Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "", mode);
                return;
            }
            if (mode is "hold" or "contend" or "orphan" or "inspect" or "check-hold")
            {
                var expected = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "";
                if (mode == "hold")
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        OwnerScenario.RunAsync(new Bootstrap(root, "1"), root, mode, expected));
                    await Assert.ThrowsAsync<InvalidDataException>(() => OwnerScenario.RunAsync(store, root, mode, "wrong"));
                    Assert.False(File.Exists(Path.Join(root, "installation")));
                }
                await OwnerScenario.RunAsync(store, root, mode, expected);
                return;
            }
            if (mode == "compete")
            {
                await InteractiveRace.CompeteAsync(store, Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "");
                return;
            }
            if (mode is "mismatch" or "server")
            {
                await VerifyTls(root, cluster, mode, Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "");
                return;
            }
            if (mode == "reopen")
            {
                var expected = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_STAMP") ?? "";
                await using var reopened = await store.OpenAsync(expected);
                var run = await reopened.Runs.SingleAsync(r => r.Status == RunStatus.Running && r.Input == "Synthetic", TestContext.Current.CancellationToken);
                var saved = await reopened.Threads.SingleAsync(t => t.Id == run.ThreadId, TestContext.Current.CancellationToken);
                Assert.Equal(run.Id, saved.ActiveRunId);
                Assert.Equal(instant, run.StartedUtc);
                await ConversationValues.VerifyAsync(reopened);
                await OwnerPages.CheckAsync((owner, cursor) => PageAsync(store, expected, owner, cursor));
                await CheckpointRace.ReopenAsync(reopened);
                await RevisionRace.ReopenAsync(reopened);
                await InteractiveRace.ReopenAsync(reopened);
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

    private static async Task VerifyTls(string root, string cluster, string mode, string stamp)
    {
        var client = new Bootstrap(root, cluster, Transport.MutualTls);
        Assert.Throws<InvalidDataException>(() => client.Connection(true));
        async Task RejectCertificate(Bootstrap route)
        {
            var error = await Assert.ThrowsAsync<NpgsqlException>(() => route.OpenAsync(stamp));
            Assert.IsType<System.Security.Authentication.AuthenticationException>(error.GetBaseException());
        }

        if (mode == "mismatch")
        {
            await RejectCertificate(client);
            return;
        }
        await using var db = await client.OpenAsync(stamp);
        var secure = await db.Database.SqlQueryRaw<bool>("""
            SELECT ssl AND version IN ('TLSv1.2', 'TLSv1.3') AND client_dn IS NOT NULL
                AND inet_server_addr() = '127.0.0.1'::inet AS "Value"
            FROM pg_stat_ssl WHERE pid = pg_backend_pid()
            """).SingleAsync();
        Assert.True(secure);
        await ConversationValues.VerifyAsync(db);
        await RejectCertificate(new Bootstrap(root, cluster, Transport.WrongCa));
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            new Bootstrap(root, cluster, Transport.WrongClient).OpenAsync(stamp));
        Assert.Equal(PostgresErrorCodes.InvalidAuthorizationSpecification, denied.SqlState);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new Bootstrap(root, "1", Transport.MutualTls).OpenAsync(stamp));
    }

    // PostgreSQL equivalent of the unfiltered owner and cursor portion of RunsAsync.
    private static async Task<Guid[]> PageAsync(Bootstrap store, string stamp, Guid owner, Guid? before)
    {
        await using var db = await store.OpenAsync(stamp);
        return await db.Database.SqlQuery<Guid>($"""
            SELECT c."RunId" AS "Value"
              FROM af."ScheduleChanges" c
              JOIN af."Schedules" s ON s."Id" = c."Schedule"
              JOIN af."Occurrences" o ON o."Id" = c."AdmittedOccurrence"
                AND o."Schedule" = c."Schedule" AND o."Revision" = c."Revision"
             WHERE s."Owner" = {owner} AND c."RunId" IS NOT NULL AND o."State" = 'Admitted'
               AND (CAST({before} AS uuid) IS NULL OR (c."Recorded", c."Schedule", c."Version") <
                   (SELECT x."Recorded", x."Schedule", x."Version" FROM af."ScheduleChanges" x
                       JOIN af."Schedules" y ON y."Id" = x."Schedule" WHERE x."RunId" = {before} AND y."Owner" = {owner}))
             ORDER BY c."Recorded" DESC, c."Schedule" DESC, c."Version" DESC
             LIMIT 2
            """).ToArrayAsync();
    }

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
        await using var setup = await store.ConnectAsync(true);
        await OwnerPages.SeedAsync(setup);
        await using var staleWriter = await store.ConnectAsync(true);
        await OwnerPages.RetireAsync(setup, staleWriter);
        await OwnershipProbe.ExerciseAsync(store, stamp);
        await RevisionRace.ExerciseAsync(store, stamp);
        await InteractiveRace.SeedAsync(store, stamp);
    }
}
