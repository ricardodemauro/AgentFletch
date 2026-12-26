using System.Reflection;
using AgentFletch.Workers;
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
        internal ChatBarrier? BeforeApply;
        internal Action<Guid>? Reading;
        internal bool After;
        internal ChatBarrier? Poll;
        internal Func<TaskChange, bool>? Lose;
        internal TaskChange? Lost;
        internal bool FailProof { get; set; }
        internal TaskCompletionSource ProofFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IPersistentTaskStore.ReadViewAsync))
                Reading?.Invoke((Guid)args![0]!);
            if (targetMethod!.Name == nameof(IAgentStore.BeginToolAsync) && Begin != null)
                return GateBeginAsync(targetMethod, args!);
            if (targetMethod.Name == nameof(IPersistentTaskStore.StoppedAsync) && Poll != null)
                return PollAsync((Guid)args![0]!, (CancellationToken)args[1]!);
            if (targetMethod.Name == nameof(IPersistentTaskStore.ApplyAsync) && args is [TaskChange change, CancellationToken token])
                return CommitAsync(change, token);
            if (targetMethod.Name == nameof(IPersistentTaskStore.ProveAsync) && FailProof)
            {
                ProofFailed.TrySetResult();
                throw new IOException("Proof unavailable.");
            }
            return targetMethod.Invoke(Store, args);
        }
        private async ValueTask<bool> CommitAsync(TaskChange change, CancellationToken token)
        {
            if (BeforeApply != null) await BeforeApply.WaitAsync(token);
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

    [Fact]
    public async Task FailedProofLeavesOwnedSiblingAbleToSettle()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Assign(), Say("first"), Say("second"));
            using var b = new ScriptedChatClient(Effect(), Say("other"), Say("finished"));
            var probe = new Probe(gate);
            var fixture = await Intercept(folder.FullName, a, b, probe);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await Prompt();
            var first = await Next(Start);
            var sibling = Deliver(first);
            await gate.Entered.WaitAsync(Deadline, Token);
            await Prompt();
            var second = await Next(Start);
            fixture.Lose = c => c.Terminal != null;
            fixture.FailProof = true;
            await Assert.ThrowsAsync<IOException>(() => Deliver(second));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt());
            fixture.FailProof = false;
            gate.Release();
            Assert.Contains(await sibling, e => e is RunEnded { Result.Run.Status: RunStatus.Completed });
            await Assert.ThrowsAsync<InvalidOperationException>(() => State().AsTask());
            await _runner.ReconcileTaskDispatchAsync(Token);
            Assert.Empty(await Deliver(first));
            Assert.Empty(await Deliver(second));
            await Step(Result);
            await Step(Result);
            Assert.Empty((await State()).Pending);
            Assert.Equal(1, probe.Count);
            Assert.Equal(3, b.Requests.Length);
        }
        finally { gate.Release(); folder.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleAbortCannotRetargetSuccessorOrItsAttachment(bool active)
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient();
            using var b = new ScriptedChatClient();
            var fixture = await Intercept(folder.FullName, a, b, new Probe());
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await using var owner = new OwnerProcess(folder.FullName, "parent", _root);
            await owner.ReadAsync();
            await owner.ReleaseAsync();
            Assert.Equal("parent", await owner.ReadAsync());
            fixture.BeforeApply = gate;
            var abort = _runner.AbortLinkedAsync(_root, Token).AsTask();
            await gate.Entered.WaitAsync(Deadline, Token);
            await owner.ReleaseAsync();
            Assert.Equal("done 1", await owner.ReadAsync());
            await using var next = new OwnerProcess(folder.FullName, active ? "parent" : "publish", _root);
            await next.ReadAsync();
            await next.ReleaseAsync();
            Assert.Equal(active ? "parent" : "done 1", await next.ReadAsync());
            gate.Release();
            Assert.False(await abort);
            Assert.False((await State()).Paused);
            if (active)
            {
                await next.ReleaseAsync();
                Assert.Equal("done 1", await next.ReadAsync());
                Assert.Equal(RunStatus.Completed, (await fixture.Store.ReadAsync(_root, Token)).Runs.Last().Status);
            }
            else Assert.Equal(Start, (await Next(Start)).Kind);
        }
        finally { gate.Release(); folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperationIdsRejectOtherRootsAndKindsWithoutPoisoning(bool sqlite)
    {
        var dir = Directory.CreateTempSubdirectory();
        var effects = new TwoEffects();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Assign(), Say("summary"));
            using var b = new ScriptedChatClient(Effect(), Effect());
            Guid creation = default;
            bool Record(TaskChange c)
            {
                if (c.ExpectedVersion == null) creation = c.Operation;
                return false;
            }
            if (sqlite)
            {
                var barrier = await Intercept(dir.FullName, a, b, effects);
                barrier.Lose = Record;
            }
            else
            {
                var port = DispatchProxy.Create<IAtomicTaskStore, FaultingStore>();
                ((FaultingStore)port).Store = _store;
                ((FaultingStore)port).FailWrite = Record;
                _parent = new("a", "", a);
                var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b, [effects]))]);
                _runner = AgentRunner.CreateDelegating(port, registry, [new("a", "b")], [new("a", "b")]);
            }
            var operation = Guid.NewGuid();
            for (int i = 0; i < 2; i++)
            {
                _root = (await _runner.CreateThreadAsync("a", Token)).Id;
                Assert.NotEqual(Guid.Empty, creation);
                await Prompt();
                var running = Deliver(await Next(Start));
                await effects.Gates[i].Entered.WaitAsync(Deadline, Token);
                effects.Gates[i].Release();
                await running;
                var hold = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
                async Task Conflict(Guid id)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearTaskEffectHoldAsync(hold, id, Token).AsTask());
                    var current = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
                    Assert.Equal(hold.ChangeSequence, current.ChangeSequence);
                    Assert.Equal(hold.RunId, current.RunId);
                    await _runner.ReconcileTaskDispatchAsync(Token);
                }
                await Conflict(creation);
                if (i == 1) await Conflict(operation);
                var valid = i == 0 ? operation : Guid.NewGuid();
                Assert.True(await _runner.ClearTaskEffectHoldAsync(hold, valid, Token));
                Assert.True(await _runner.ClearTaskEffectHoldAsync(hold, valid, Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearTaskEffectHoldAsync(hold, creation, Token).AsTask());
            }
            await Step(Result);
            Assert.Empty((await State()).Pending);
            Assert.Equal(2, effects.Count);
        }
        finally { foreach (var gate in effects.Gates) gate.Release(); dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostRecoveryAcknowledgementSurvivesClearanceAndLaterWrites(bool fail)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("summary"));
            using var b = new ScriptedChatClient();
            var fixture = await Intercept(dir.FullName, a, b, new Probe());
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await Prompt();
            var start = await Next(Start);
            TaskRunObservation observed;
            await using (var owner = new OwnerProcess(dir.FullName, "execute", _root, start.DeliveryId))
            {
                await owner.ReadAsync();
                await owner.ReleaseAsync();
                Assert.Equal("executing", await owner.ReadAsync());
                observed = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
            }
            fixture.Lose = c => c.Recovery != null;
            fixture.FailProof = fail;
            var recovery = Guid.NewGuid();
            var original = _runner;
            await Assert.ThrowsAsync<IOException>(() => original.RecoverTaskRunAsync(observed, recovery, Token).AsTask());
            await DurableRoot(dir.FullName, a, b);
            var hold = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearTaskEffectHoldAsync(hold, recovery, Token).AsTask());
            var clearance = Guid.NewGuid();
            Assert.True(await _runner.ClearTaskEffectHoldAsync(hold, clearance, Token));
            await Step(Result);
            fixture.FailProof = false;
            await original.ReconcileTaskDispatchAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => original.RecoverTaskRunAsync(observed, clearance, Token).AsTask());
            var settled = await original.RecoverTaskRunAsync(observed, recovery, Token);
            Assert.Equal(RunStatus.Interrupted, settled.Status);
            Assert.Equal(observed.RunId, settled.Id);
            Assert.True(await original.ClearTaskEffectHoldAsync(hold, clearance, Token));
            Assert.Empty((await original.ReadLinkedAsync(_root, Token)).Pending);
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(dir.FullName, "effects"), Token));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task FailedProofLeavesWorkerSiblingSettledAndOnlyFaultedIdQuarantined()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Detach(), Detach(), Say("first"), Say("second"));
            using var b = new ScriptedChatClient(Effect(), Say("other"), Say("finished"));
            var probe = new Probe(gate);
            var fixture = await Intercept(folder.FullName, a, b, probe);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            var worker = new DelegationWorker(_runner, 2);
            await worker.StartAsync(Token);
            await Prompt();
            await gate.Entered.WaitAsync(Deadline, Token);
            fixture.Lose = c => c.Terminal?.DeliveryId != null;
            fixture.FailProof = true;
            await Prompt();
            await fixture.ProofFailed.Task.WaitAsync(Deadline, Token);
            fixture.FailProof = false;
            gate.Release();
            var failure = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
            Assert.Equal(fixture.Lost!.Terminal!.Id, Assert.Single(failure.Report.UnresolvedRunIds));
            await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask());
            var stored = (await fixture.Store.ReadTasksAsync(_root, Token)).Tree;
            Assert.Equal(2, stored.Receipts.Length);
            Assert.All(stored.Receipts, r => Assert.Equal(RunStatus.Completed, r.Status));
            Assert.Equal(2, stored.Pending.Length);
            await _runner.ReconcileTaskDispatchAsync(Token);
            await using var replacement = new DelegationWorker(_runner);
            await replacement.StartAsync(Token);
            await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
            Assert.Empty((await State()).Pending);
            Assert.Equal(1, probe.Count);
            Assert.Equal(3, b.Requests.Length);
        }
        finally { gate.Release(); folder.Delete(true); }
    }

    [Fact]
    public async Task AbortRetriesQueueConflictOnOriginalRunAndLeavesInputPaused()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient();
            using var b = new ScriptedChatClient();
            var fixture = await Intercept(folder.FullName, a, b, new Probe());
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await using var owner = new OwnerProcess(folder.FullName, "parent", _root);
            await owner.ReadAsync();
            await owner.ReleaseAsync();
            Assert.Equal("parent", await owner.ReadAsync());
            fixture.BeforeApply = gate;
            var abort = _runner.AbortLinkedAsync(_root, Token).AsTask();
            await gate.Entered.WaitAsync(Deadline, Token);
            var queued = await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "later", cancellationToken: Token);
            gate.Release();
            Assert.True(await abort);
            await owner.ReleaseAsync();
            Assert.StartsWith("done ", await owner.ReadAsync());
            var snapshot = await fixture.Store.ReadAsync(_root, Token);
            Assert.Equal(RunStatus.Cancelled, Assert.Single(snapshot.Runs).Status);
            Assert.Equal(queued, Assert.Single(snapshot.PendingInputs));
            Assert.True((await State()).Paused);
            Assert.False(await _runner.AbortLinkedAsync(_root, Token));
        }
        finally { gate.Release(); folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterRootFailureCannotStrandRolledBackClaim(bool cancel)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Detach(), Say("observed"));
            using var b = new ScriptedChatClient(Effect(), Say("done"));
            var probe = new Probe();
            var fixture = await Intercept(dir.FullName, a, b, probe);
            await _runner.CreateThreadAsync("a", Token);
            await _runner.CreateThreadAsync("a", Token);
            // Discover this runner's enumeration order without relying on GUID ordering.
            List<Guid> order = [];
            fixture.Reading = order.Add;
            await _runner.ReconcileTaskDispatchAsync(Token);
            fixture.Reading = null;
            Assert.Equal(2, order.Count);
            _root = order[0];
            ExecuteTaskSql(dir.FullName, "CREATE TRIGGER rollback_claim BEFORE INSERT ON Receipts BEGIN SELECT RAISE(ABORT, 'rollback'); END");
            fixture.FailProof = true;
            var worker = new DelegationWorker(_runner);
            await worker.StartAsync(Token);
            await Prompt();
            var failed = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
            var proposed = Assert.Single(failed.Report.UnresolvedRunIds);
            await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask());
            var state = (await fixture.Store.ReadTasksAsync(_root, Token)).Tree;
            Assert.Empty(state.Receipts);
            var pending = Assert.Single(state.Pending);
            Assert.Equal(Start, pending.Kind);
            Assert.Empty(b.Requests);

            ExecuteTaskSql(dir.FullName, "DROP TRIGGER rollback_claim");
            fixture.FailProof = false;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
            List<Guid> reads = [];
            fixture.Reading = root =>
            {
                reads.Add(root);
                if (root != order[1]) return;
                if (cancel) source.Cancel();
                else throw new IOException("Second root unavailable.");
            };
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _runner.ReconcileTaskDispatchAsync(source.Token).AsTask());
            else
                await Assert.ThrowsAsync<IOException>(() => _runner.ReconcileTaskDispatchAsync(source.Token).AsTask());
            Assert.Equal(order, reads);
            fixture.Reading = null;
            await _runner.ReconcileTaskDispatchAsync(Token);
            await using var replacement = new DelegationWorker(_runner);
            await replacement.StartAsync(Token);
            await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
            Assert.Empty((await replacement.StopAsync(Token)).UnresolvedRunIds);
            var final = await State();
            Assert.Equal([Start, Result], final.Receipts.Select(r => r.Delivery.Kind));
            Assert.Equal(pending, final.Receipts[0].Delivery);
            Assert.DoesNotContain(final.Receipts, r => r.RunId == proposed);
            Assert.Equal(1, probe.Count);
            Assert.Equal(2, b.Requests.Length);
        }
        finally { dir.Delete(true); }
    }
}
