using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

public class SqliteAgentStoreTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string FileName => Path.Combine(_folder.FullName, "agentfletch.db");
    private Task<SqliteAgentStore> OpenAsync() => SqliteAgentStore.OpenAsync(_folder.FullName, Token);
    public void Dispose() => _folder.Delete(true);

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = FileName, Pooling = false, ForeignKeys = true }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task MigrationAndPrivateLocation()
    {
        var store = await OpenAsync();
        var thread = await store.CreateThreadAsync("agent", Token);
        Execute("SELECT MigrationId FROM __EFMigrationsHistory");
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReadAsync(Guid.NewGuid(), Token).AsTask());
        var reopened = await OpenAsync();
        Assert.Equal(thread, (await reopened.ReadAsync(thread.Id, Token)).Thread);
        if (!OperatingSystem.IsWindows())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(mode, File.GetUnixFileMode(FileName));
            File.SetUnixFileMode(FileName, mode | UnixFileMode.OtherRead);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(OpenAsync);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeparateConnectionsRaceForThreadOrGlobalRunId(bool sameThread)
    {
        var first = await OpenAsync();
        var second = await OpenAsync();
        var thread = await first.CreateThreadAsync("one", Token);
        var other = sameThread ? thread : await second.CreateThreadAsync("two", Token);
        var a = new Run(Guid.NewGuid(), thread.Id, "one", RunStatus.Created);
        var b = new Run(sameThread ? Guid.NewGuid() : a.Id, other.Id, "two", RunStatus.Created);
        using var barrier = new Barrier(2);
        var token = Token;
        Task<bool> Race(SqliteAgentStore store, Run run) => Task.Run(async () =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10), token))
                throw new TimeoutException();
            try { await store.StartRunAsync(run, 0, token); return true; }
            catch (InvalidOperationException) { return false; }
        }, token);

        var results = await Task.WhenAll(Race(first, a), Race(second, b));
        Assert.NotEqual(results[0], results[1]);
        var (owner, foreign, accepted, rejected) = results[0] ? (first, second, a, b) : (second, first, b, a);
        var snapshot = await foreign.ReadAsync(accepted.ThreadId, Token);
        Assert.Equal(accepted.Input, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(snapshot.Messages).Content)).Text);
        if (!sameThread)
            Assert.Empty((await owner.ReadAsync(rejected.ThreadId, Token)).Runs);
        var end = accepted with { Status = RunStatus.Completed };
        await Assert.ThrowsAsync<InvalidOperationException>(() => foreign.CommitAsync(end, 1, [], Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            foreign.RecoverInterruptedRunAsync(end.ThreadId, end.Id, 1, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.CommitAsync(end, 0, [], Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            owner.CommitAsync(end with { Input = "changed" }, 1, [], Token).AsTask());
        await owner.CommitAsync(end, 1, [], Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => foreign.StartRunAsync(accepted, 2, Token).AsTask());
        Assert.Equal(RunStatus.Running, Assert.Single(snapshot.Runs).Status);
        Assert.Null((await foreign.ReadAsync(end.ThreadId, Token)).Thread.ActiveRunId);
    }

    [Fact]
    public async Task DatabaseFailureRollsBackStartAndResultWithTranscript()
    {
        var store = await OpenAsync();
        var reader = await OpenAsync();
        var thread = await store.CreateThreadAsync("id", Token);
        var fresh = new Run(Guid.NewGuid(), thread.Id, "ask", RunStatus.Created);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.StartRunAsync(fresh, 0, cancelled).AsTask());
        Execute("CREATE TRIGGER stop AFTER INSERT ON Messages BEGIN SELECT RAISE(ABORT,'test'); END");
        await Assert.ThrowsAsync<DbUpdateException>(() => store.StartRunAsync(fresh, 0, Token).AsTask());
        var empty = await reader.ReadAsync(thread.Id, Token);
        Assert.Equal(thread, empty.Thread);
        Assert.Empty(empty.Messages);
        Assert.Empty(empty.Runs);
        Execute("DROP TRIGGER stop");
        await store.StartRunAsync(fresh, 0, Token);

        var run = fresh with { Status = RunStatus.Running, ToolCalls = 1, ModelCalls = 1 };
        var stamp = new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.FromHours(2));
        var call = new ToolCallBlock("A", "echo", JsonElement.Parse("""{"input":"hello"}"""));
        var assistant = new AgentMessage(thread.Id, run.Id, 1, stamp, MessageRole.Assistant,
            [new TextBlock("before"), call, new TextBlock("after")]);
        await store.CommitAsync(run, 1, [assistant], Token);
        var reply = new AgentMessage(thread.Id, run.Id, 2, stamp, MessageRole.Tool,
            [new ToolResultBlock("A", "echo", "ok", false, JsonElement.Parse("null"))]);
        var end = run with { Status = RunStatus.Completed };
        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitAsync(end, 2, [reply], Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.BeginToolAsync(thread.Id, run.Id, 2, "A", Token).AsTask());
        await store.BeginToolAsync(thread.Id, run.Id, 2, "A", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.BeginToolAsync(thread.Id, run.Id, 3, "A", Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.CommitAsync(end, 3, [reply], cancelled).AsTask());
        Execute("CREATE TRIGGER stop AFTER UPDATE OF Result ON ToolInvocations BEGIN SELECT RAISE(ABORT,'test'); END");
        await Assert.ThrowsAsync<DbUpdateException>(() => store.CommitAsync(end, 3, [reply], Token).AsTask());
        var active = await reader.ReadAsync(thread.Id, Token);
        Assert.Equal(thread with { Revision = 3, ActiveRunId = run.Id }, active.Thread);
        Assert.Equal(run, Assert.Single(active.Runs));
        Assert.Equal(2, active.Messages.Length);
        Assert.Equal(InvocationStatus.Executing, Assert.Single(active.Invocations).Status);
        Assert.Null(active.Invocations[0].Result);
        Execute("DROP TRIGGER stop");
        await store.CommitAsync(end, 3, [reply], Token);

        var reopened = await OpenAsync();
        var done = await reopened.ReadAsync(thread.Id, Token);
        Assert.Equal(thread with { Revision = 4 }, done.Thread);
        Assert.Equal(end, Assert.Single(done.Runs));
        Assert.Equal([0L, 1L, 2L], done.Messages.Select(m => m.Ordinal));
        Assert.Equal(stamp.UtcDateTime, done.Messages[1].CreatedUtc.UtcDateTime);
        Assert.Equal(TimeSpan.Zero, done.Messages[1].CreatedUtc.Offset);
        Assert.Collection(done.Messages[1].Content,
            block => Assert.Equal("before", Assert.IsType<TextBlock>(block).Text),
            block => Assert.Equal("hello", Assert.IsType<ToolCallBlock>(block).Arguments.GetProperty("input").GetString()),
            block => Assert.Equal("after", Assert.IsType<TextBlock>(block).Text));
        Assert.Equal(JsonValueKind.Null, Assert.Single(done.Invocations).Result!.Details!.Value.ValueKind);

        Assert.Equal(19, Assert.Throws<SqliteException>(() =>
            Execute("INSERT INTO Messages SELECT * FROM Messages LIMIT 1")).SqliteErrorCode);
        Assert.Equal(19, Assert.Throws<SqliteException>(() => Execute("""
            INSERT INTO ToolInvocations (RunId,CallId,Position,Name,Arguments,Status,RequestedUtc)
            SELECT RunId,CallId,99,Name,Arguments,Status,RequestedUtc FROM ToolInvocations
            """)).SqliteErrorCode);
        Execute("INSERT INTO QueuedInputs SELECT Id,0,0,'text',NULL,'Pending' FROM Threads");
        Assert.Equal(19, Assert.Throws<SqliteException>(() =>
            Execute("INSERT INTO QueuedInputs SELECT * FROM QueuedInputs")).SqliteErrorCode);
        Assert.Equal("text", Assert.Single((await reader.ReadAsync(thread.Id, Token)).PendingInputs).Text);
    }
}
