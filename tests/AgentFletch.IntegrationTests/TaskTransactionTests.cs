using System.Reflection;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Data.Sqlite;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    // Gate real commits on either side of the irrevocable dispatch decision.
    // A lost response throws only after the adapter has finished its write.
    public class TransactionBarrier : DispatchProxy
    {
        internal SqliteAgentStore Store = null!;
        internal ChatBarrier? Begin;
        internal bool After;
        internal ChatBarrier? Poll;
        internal Func<TaskChange, bool>? Lose;
        internal TaskChange? Lost;
        internal bool FailProof { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IAgentStore.BeginToolAsync) && Begin != null)
                return GateBeginAsync(targetMethod, args!);
            if (targetMethod.Name == nameof(IPersistentTaskStore.StoppedAsync) && Poll != null)
                return PollAsync((Guid)args![0]!, (CancellationToken)args[1]!);
            if (targetMethod.Name == nameof(IPersistentTaskStore.ApplyAsync) && args is [TaskChange change, CancellationToken token])
                return CommitAsync(change, token);
            if (targetMethod.Name == nameof(IPersistentTaskStore.ProveAsync) && FailProof)
                throw new IOException("Proof unavailable.");
            return targetMethod.Invoke(Store, args);
        }
        private async ValueTask<bool> CommitAsync(TaskChange change, CancellationToken token)
        {
            var result = await ((IPersistentTaskStore)Store).ApplyAsync(change, token);
            if (result && Lost == null && Lose?.Invoke(change) == true)
            {
                Lost = change;
                throw new IOException("Response lost.");
            }
            return result;
        }
        private async ValueTask<System.Collections.Immutable.ImmutableHashSet<Guid>> PollAsync(Guid id, CancellationToken token)
        {
            await Poll!.WaitAsync(token);
            return await ((IPersistentTaskStore)Store).StoppedAsync(id, token);
        }
        private async ValueTask<AgentThread> GateBeginAsync(MethodInfo method, object?[] args)
        {
            if (!After)
                await Begin!.WaitAsync(Token);
            var thread = await (ValueTask<AgentThread>)method.Invoke(Store, args)!;
            if (After)
                await Begin!.WaitAsync(Token);
            return thread;
        }
    }

    private async Task<TransactionBarrier> Intercept(string folder, ScriptedChatClient a, ScriptedChatClient b, ITool tool)
    {
        var port = DispatchProxy.Create<IPersistentTaskStore, TransactionBarrier>();
        var barrier = (TransactionBarrier)port;
        barrier.Store = await SqliteAgentStore.OpenAsync(folder, Token);
        _parent = new("a", "", a);
        var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b, [tool]))]);
        _runner = AgentRunner.CreateDelegating(port, registry, [new("a", "b")], [new("a", "b")]);
        return barrier;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteStopOrdersAgainstExecutingCommit(bool after)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign());
            using var b = new ScriptedChatClient(Effect(), Say("done"));
            var toolGate = new ChatBarrier();
            var probe = new Probe(toolGate);
            var fixture = await Intercept(folder.FullName, a, b, probe);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await Prompt();
            var start = await Next(Start);
            await using var remote = new OwnerProcess(folder.FullName, "cancel", _root, start.TaskId);
            Assert.Equal(_root.ToString(), await remote.ReadAsync());
            fixture.Begin = new();
            fixture.Poll = new();
            fixture.After = after;
            var run = Deliver(start);
            try
            {
                await fixture.Begin.Entered.WaitAsync(Deadline, Token);
                await remote.ReleaseAsync();
                Assert.Equal("True", await remote.ReadAsync());
                var current = await fixture.Store.ReadAsync(start.ToThreadId, Token);
                Assert.NotNull(current.Thread.ActiveRunId);
                Assert.Equal(after ? InvocationStatus.Executing : InvocationStatus.Pending, Assert.Single(current.Invocations).Status);
                Assert.Equal(0, probe.Count);
                fixture.Begin.Release();
                if (after)
                {
                    await toolGate.Entered.WaitAsync(Deadline, Token);
                    Assert.Equal(1, probe.Count);
                    Assert.Equal(current.Thread.ActiveRunId, (await fixture.Store.ReadAsync(start.ToThreadId, Token)).Thread.ActiveRunId);
                }
            }
            finally
            {
                fixture.Begin.Release();
                toolGate.Release();
                fixture.Poll.Release();
            }
            await run;
            var ended = await fixture.Store.ReadAsync(start.ToThreadId, Token);
            Assert.Null(ended.Thread.ActiveRunId);
            var call = Assert.Single(ended.Invocations);
            Assert.NotNull(call.Result);
            if (!after)
                Assert.Equal(InvocationStatus.Rejected, call.Status);
            Assert.Equal(after ? 1 : 0, probe.Count);
            await DurableRoot(folder.FullName, a, b, probe);
            Assert.Empty(await Deliver(start));
        }
        finally { folder.Delete(true); }
    }

    private static void ExecuteTaskSql(string folder, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(folder, "agentfletch.db"), ForeignKeys = true, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task SqliteRollsBackAdmissionAndProvesLostCreationAndSettlement()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("synthesis"));
            using var b = new ScriptedChatClient(Effect(), Say("done"));
            var probe = new Probe();
            var fixture = await Intercept(folder.FullName, a, b, probe);
            fixture.Lose = c => c.ExpectedVersion == null;
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            var creation = fixture.Lost!;
            Assert.Equal(0, creation.Next.Sequence);
            await _runner.AttachTaskRootAsync(_root, Token);
            await Prompt();
            var start = await Next(Start);
            ExecuteTaskSql(folder.FullName, "CREATE TRIGGER reject_receipt BEFORE INSERT ON Receipts BEGIN SELECT RAISE(ABORT, 'rollback'); END");
            await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => Deliver(start));
            Assert.Empty(b.Requests);
            Assert.Empty((await State()).Receipts);
            Assert.Empty((await fixture.Store.ReadAsync(start.ToThreadId, Token)).Runs);
            Assert.Equal(start, await Next(Start));
            ExecuteTaskSql(folder.FullName, "DROP TRIGGER reject_receipt");
            fixture.Lost = null;
            fixture.Lose = c => c.Terminal != null;
            await Assert.ThrowsAsync<IOException>(() => Deliver(start));
            Assert.Empty(await Deliver(start));
            await Step(Result);
            var reopened = await DurableRoot(folder.FullName, a, b, probe);
            Assert.True(await ((IPersistentTaskStore)reopened).ProveAsync(creation));
            Assert.True(await ((IPersistentTaskStore)reopened).ProveAsync(fixture.Lost!));
            Assert.Equal(1, probe.Count);
            Assert.Equal(2, (await State()).Receipts.Length);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("DROP INDEX IX_Deliveries_Task_Kind")]
    [InlineData("INSERT INTO __EFMigrationsHistory VALUES ('99999999999999_Unknown','10.0.16')")]
    public async Task SqliteRejectsMigrationOrIndexDrift(string sql)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            await SqliteAgentStore.OpenAsync(folder.FullName, Token);
            ExecuteTaskSql(folder.FullName, sql);
            await Assert.ThrowsAsync<InvalidDataException>(() => SqliteAgentStore.OpenAsync(folder.FullName, Token));
        }
        finally { folder.Delete(true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearanceAcknowledgementSurvivesLaterTurnsAndProofFailure(bool fail)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("ack"));
            using var b = new ScriptedChatClient(Effect());
            var gate = new ChatBarrier();
            var probe = new Probe(gate);
            var fixture = await Intercept(folder.FullName, a, b, probe);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await Prompt();
            var start = await Next(Start);
            var running = Deliver(start);
            try
            {
                await gate.Entered.WaitAsync(Deadline, Token);
                await _runner.CancelLinkedAsync(_root, start.TaskId, Token);
            }
            finally { gate.Release(); }
            await running;
            var hold = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
            var operation = Guid.NewGuid();
            fixture.Lose = c => c.Clearance != null;
            fixture.FailProof = fail;
            await Assert.ThrowsAsync<IOException>(() => _runner.ClearTaskEffectHoldAsync(hold, operation, Token).AsTask());
            if (fail)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => State().AsTask());
                fixture.FailProof = false;
                await _runner.ReconcileTaskDispatchAsync(Token);
            }
            await Step(Result);
            var store = await DurableRoot(folder.FullName, a, b, probe);
            var before = await store.ReadTasksAsync(_root, Token);
            Assert.True(await _runner.ClearTaskEffectHoldAsync(hold, operation, Token));
            Assert.False(await _runner.ClearTaskEffectHoldAsync(hold, Guid.NewGuid(), Token));
            Assert.Equal(before.Version, (await store.ReadTasksAsync(_root, Token)).Version);
            Assert.Equal(1, probe.Count);
        }
        finally { folder.Delete(true); }
    }
}
