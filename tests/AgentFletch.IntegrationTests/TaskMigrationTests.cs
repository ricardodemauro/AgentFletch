using AgentFletch.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    [Theory]
    [InlineData("20261225210336_InitialStore")]
    [InlineData("20261226022036_Handoffs")]
    [InlineData("20261226215831_DelegationTasks")]
    [InlineData("20261231133002_ScheduleTimeout")]
    public async Task MigrationKeepsActiveLegacyLeaseAndQueue(string migration)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var folder = dir.FullName;
            var file = Path.Combine(folder, "agentfletch.db");
            var id = Guid.NewGuid();
            var run = Guid.NewGuid();
            var options = new DbContextOptionsBuilder<ConversationDb>().UseSqlite(
                new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()).Options;
            using (var db = new ConversationDb(options))
            {
                await db.GetService<IMigrator>().MigrateAsync(migration, Token);
                var now = DateTimeOffset.UtcNow;
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO Threads(Id,AgentId,CreatedUtc,UpdatedUtc,Revision,ActiveRunId)
                    VALUES({id},'original',{now},{now},1,{run});
                    INSERT INTO Runs(Id,ThreadId,Position,Input,Status,ModelCalls,ToolCalls,Revision,StartedUtc)
                    VALUES({run},{id},0,'accepted',1,0,0,1,{now});
                    INSERT INTO QueuedInputs(ThreadId,Position,Kind,Text,State)
                    VALUES({id},7,1,'pending','Pending');
                    """, Token);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var store = await SqliteAgentStore.OpenAsync(folder, Token);
            var snapshot = await store.ReadAsync(id, Token);
            Assert.Null(snapshot.LinkedRootId);
            Assert.Equal(run, snapshot.Thread.ActiveRunId);
            Assert.Equal("accepted", Assert.Single(snapshot.Runs).Input);
            await store.RecoverInterruptedRunAsync(id, run, 1, Token);
            var reopened = await SqliteAgentStore.OpenAsync(folder, Token);
            snapshot = await reopened.ReadAsync(id, Token);
            Assert.Equal(7, Assert.Single(snapshot.PendingInputs).Position);
            Assert.Equal(RunStatus.Interrupted, Assert.Single(snapshot.Runs).Status);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RejectDowngradeWithLiveTaskLeaseAndReceipt()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new AgentFletch.UnitTests.TestSupport.ScriptedChatClient(Assign());
            using var b = new AgentFletch.UnitTests.TestSupport.ScriptedChatClient(Say("done"));
            var store = await DurableRoot(dir.FullName, a, b);
            await Prompt();
            var start = await Next(DeliveryKind.Start);
            await using var stream = _runner.DeliverAsync(_root, start.DeliveryId, Token).GetAsyncEnumerator(Token);
            Assert.True(await stream.MoveNextAsync());
            var receipt = Assert.Single((await State()).Receipts);
            using var db = new ConversationDb(new DbContextOptionsBuilder<ConversationDb>().UseSqlite(
                new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "agentfletch.db"), Pooling = false }.ToString()).Options);
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                db.GetService<IMigrator>().MigrateAsync("20261226022036_Handoffs", Token));
            var reopened = await SqliteAgentStore.OpenAsync(dir.FullName, Token);
            var child = await reopened.ReadAsync(start.ToThreadId, Token);
            Assert.Equal(_root, child.LinkedRootId);
            Assert.Equal(_root, (await reopened.ReadAsync(_root, Token)).LinkedRootId);
            Assert.Equal(receipt.RunId, child.Thread.ActiveRunId);
            Assert.Equal(receipt, Assert.Single((await reopened.ReadTasksAsync(_root, Token)).Tree.Receipts));
            while (await stream.MoveNextAsync()) { }
            Assert.Equal(RunStatus.Completed, Assert.Single((await State()).Receipts).Status);
        }
        finally { dir.Delete(true); }
    }
}
