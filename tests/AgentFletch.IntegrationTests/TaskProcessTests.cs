using System.Diagnostics;
using AgentFletch.Workers;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private sealed class OwnerProcess : IAsyncDisposable
    {
        private readonly Process _process;
        public OwnerProcess(string folder, string action, Guid root = default, Guid correlation = default)
        {
            _process = Process.Start(new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "AgentFletch.TaskFixture.dll"), folder, action, root.ToString(), correlation.ToString() }
            })!;
        }

        public async Task<string> ReadAsync()
        {
            var result = await _process.StandardOutput.ReadLineAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(45), Token);
            return result ?? throw new InvalidOperationException(await _process.StandardError.ReadToEndAsync(Token));
        }

        public Task ReleaseAsync() => _process.StandardInput.WriteLineAsync("go");

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
                _process.Kill(true);
            await _process.WaitForExitAsync(CancellationToken.None);
            _process.Dispose();
        }
    }

    [Fact]
    public async Task KilledProcessesResumeOnlyPendingWorkAndRaceForOneReceipt()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            await using (var publisher = new OwnerProcess(folder.FullName, "publish"))
            {
                _root = Guid.Parse(await publisher.ReadAsync());
                await publisher.ReleaseAsync();
                Assert.Equal("done 1", await publisher.ReadAsync());
            }
            List<Guid> ids = [];
            foreach (var (kind, action) in new[] { (Start, "ask"), (Question, "answer"), (Answer, "finish"), (Result, "finish") })
            {
                var store = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
                var state = await store.ReadTasksAsync(_root, Token);
                var head = Assert.Single(state.Tree.Eligible);
                Assert.Equal(kind, head.Kind);
                Assert.Equal(ids.Count, state.Tree.Receipts.Length);
                ids.Add(head.DeliveryId);
                await using var first = new OwnerProcess(folder.FullName, action, _root, head.DeliveryId);
                await using var second = new OwnerProcess(folder.FullName, action, _root, head.DeliveryId);
                Assert.Equal(_root.ToString(), await first.ReadAsync());
                Assert.Equal(_root.ToString(), await second.ReadAsync());
                await Task.WhenAll(first.ReleaseAsync(), second.ReleaseAsync());
                var replies = await Task.WhenAll(first.ReadAsync(), second.ReadAsync());
                Assert.Equal(["done 0", "done 1"], replies.Order());
            }
            for (int i = 0; i < 2; i++)
            {
                var store = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
                var state = await store.ReadTasksAsync(_root, Token);
                Assert.Empty(state.Tree.Pending);
                Assert.Equal(ids, state.Tree.Receipts.Select(r => r.Delivery.DeliveryId));
                Assert.Equal(ids.Order(), state.AuthorizedDeliveries);
                var view = await ((IPersistentTaskStore)store).ReadViewAsync(_root, Token);
                var archive = Assert.Single(view.Image.Answered).Value;
                Assert.Equal("Which file?", archive.Question.Text);
                Assert.Equal("B", archive.Answer.Text);
                Assert.Equal(ids[1], archive.QuestionDeliveryId);
                Assert.Equal(ids[2], archive.Answer.DeliveryId);
            }
        }
        finally { folder.Delete(true); }
    }

    private async Task<SqliteAgentStore> DurableRoot(string directory, ScriptedChatClient lead, ScriptedChatClient child, ITool? tool = null)
    {
        var store = await SqliteAgentStore.OpenAsync(directory, Token);
        _parent = new("a", "", lead);
        var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", child, tool == null ? [] : [tool]))]);
        _runner = AgentRunner.CreateDelegating(store, registry, [new("a", "b")], [new("a", "b")]);
        if (_root == Guid.Empty)
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
        else
            await _runner.AttachTaskRootAsync(_root, Token);
        return store;
    }

    [Theory]
    [InlineData("claimed")]
    [InlineData("pending")]
    [InlineData("dispatched")]
    [InlineData("execute")]
    [InlineData("paired")]
    [InlineData("control")]
    [InlineData("authorization")]
    public async Task LiveOwnerBlocksRecoveryThenDeathNeverReplays(string action)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("independent"), Say("observed"));
            using var b = new ScriptedChatClient();
            var store = await DurableRoot(folder.FullName, a, b);
            await Prompt();
            var start = await Next(Start);
            TaskRunObservation observed;
            await using (var owner = new OwnerProcess(folder.FullName, action, _root, start.DeliveryId))
            {
                Assert.Equal(_root.ToString(), await owner.ReadAsync());
                await owner.ReleaseAsync();
                Assert.Equal(action == "execute" ? "executing" : action, await owner.ReadAsync());
                if (action == "authorization")
                    Assert.Contains(start.DeliveryId, (await store.ReadTasksAsync(_root, Token)).AuthorizedDeliveries);
                if (action == "control")
                {
                    Assert.Empty((await State()).Pending);
                    Assert.Null(Assert.Single((await State()).Tasks).OpenQuestion);
                }
                var stale = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RecoverTaskRunAsync(stale, Guid.NewGuid(), Token).AsTask());
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecoverInterruptedRunAsync(stale.ThreadId, stale.RunId, stale.Revision, Token).AsTask());
                Assert.Empty(await Deliver(start));
                await Prompt();
                if (action == "authorization")
                {
                    await owner.ReleaseAsync();
                    Assert.Equal("confirmed", await owner.ReadAsync());
                    Assert.Equal("done 0", await owner.ReadAsync());
                }
                observed = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RecoverTaskRunAsync(stale, Guid.NewGuid(), Token).AsTask());
            }
            var operation = Guid.NewGuid();
            await DurableRoot(folder.FullName, a, b);
            var settled = await _runner.RecoverTaskRunAsync(observed, operation, Token);
            Assert.Equal(RunStatus.Interrupted, settled.Status);
            var snapshot = await store.ReadAsync(start.ToThreadId, Token);
            Assert.Null(snapshot.Thread.ActiveRunId);
            if (action is not ("claimed" or "authorization"))
            {
                var invocation = Assert.Single(snapshot.Invocations);
                Assert.Equal(action switch
                {
                    "paired" or "control" => InvocationStatus.Succeeded,
                    "pending" => InvocationStatus.Rejected,
                    _ => InvocationStatus.Uncertain
                }, invocation.Status);
                Assert.NotNull(invocation.Result);
                if (action is "pending" or "dispatched" or "control")
                    Assert.False(File.Exists(Path.Combine(folder.FullName, "effects")));
                else
                    Assert.Equal(observed.RunId + "/call", Assert.Single(await File.ReadAllLinesAsync(Path.Combine(folder.FullName, "effects"), Token)));
            }
            if (action is "execute" or "dispatched")
                await ClearInterruptedAsync();
            await Step(Result);
            await DurableRoot(folder.FullName, a, b);
            Assert.Equal(settled, await _runner.RecoverTaskRunAsync(observed, operation, Token));
            Assert.Empty(await Deliver(start));
            Assert.Empty(b.Requests);
            Assert.Equal(2, (await State()).Receipts.Length);
            Assert.Equal(DelegationStatus.Interrupted, Assert.Single((await State()).Tasks).Status);
        }
        finally { folder.Delete(true); }
    }
    private async Task<LinkedState> WaitRemoteAsync(Func<LinkedState, bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var state = await _runner.ReadLinkedAsync(_root, timeout.Token);
            if (ready(state))
                return state;
            await Task.Delay(50, timeout.Token);
        }
    }

    [Fact]
    public async Task ParkedRemoteWorkerRediscoversDetachedQuestionAnswerAndResult()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            Dictionary<string, object?> reply = [];
            using var a = new ScriptedChatClient(Detach(), Reply(reply));
            using var b = new ScriptedChatClient(Ask("scope?"));
            var store = await DurableRoot(folder.FullName, a, b);
            await _runner.SetWakeAsync(_root, new(false, false), Token);
            await using (var local = new DelegationWorker(_runner, 1))
            {
                await local.StartAsync(Token);
                await Prompt();
                await Until(s => s.Pending.Any(d => d.Kind == Question));
            }
            var question = Assert.Single((await State()).Pending);
            Address(reply, question);
            async Task Wake(TaskDelivery notice)
            {
                await using var remote = new OwnerProcess(folder.FullName, "park", _root);
                Assert.Equal(_root.ToString(), await remote.ReadAsync());
                await remote.ReleaseAsync();
                Assert.Equal("started", await remote.ReadAsync());
                Assert.Equal("parked", await remote.ReadAsync());
                Assert.True(await _runner.RequestWakeAsync(_root, notice.DeliveryId, Token));
                await WaitRemoteAsync(s => s.Receipts.Any(r => r.Delivery == notice && r.Status == RunStatus.Completed));
                Assert.False(await _runner.RequestWakeAsync(_root, notice.DeliveryId, Token));
                await remote.ReleaseAsync();
                Assert.Equal("done 1", await remote.ReadAsync());
            }
            await Wake(question);
            await DurableRoot(folder.FullName, a, b);
            Assert.Equal(RunStatus.Completed, (await Prompt()).Run.Status);
            var answer = await Next(Answer);
            await using (var remote = new OwnerProcess(folder.FullName, "worker", _root))
            {
                await remote.ReadAsync();
                await remote.ReleaseAsync();
                Assert.Equal("started", await remote.ReadAsync());
                await WaitRemoteAsync(s => s.Pending.Any(d => d.Kind == Result));
            }
            var result = Assert.Single((await State()).Pending);
            Assert.Empty((await State()).Eligible);
            await Wake(result);
            var final = await store.ReadTasksAsync(_root, Token);
            Assert.Equal([Start, Question, Answer, Result], final.Tree.Receipts.Select(r => r.Delivery.Kind));
            Assert.Equal(answer, final.Tree.Receipts[2].Delivery);
            Assert.Empty(final.RequestedWakes);
            Assert.Equal(4, final.AuthorizedDeliveries.Length);
            Assert.Equal(new WakePolicy(false, false), final.Wake);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task RecoveringChildLeavesBusyParentAndQueueIntact()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("busy", gate), Say("queued"), Say("receipt"));
            using var b = new ScriptedChatClient();
            var store = await DurableRoot(folder.FullName, a, b);
            await Prompt();
            var start = await Next(Start);
            await using (var child = new OwnerProcess(folder.FullName, "claimed", _root, start.DeliveryId))
            {
                await child.ReadAsync();
                await child.ReleaseAsync();
                Assert.Equal("claimed", await child.ReadAsync());
            }
            var busy = Prompt();
            await gate.Entered.WaitAsync(Deadline, Token);
            var before = await store.ReadAsync(_root, Token);
            var stale = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
            var queued = await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "later", cancellationToken: Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RecoverTaskRunAsync(stale, Guid.NewGuid(), Token).AsTask());
            var observed = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
            await _runner.RecoverTaskRunAsync(observed, Guid.NewGuid(), Token);
            var after = await store.ReadAsync(_root, Token);
            Assert.Equal(before.Thread, after.Thread);
            Assert.Equal(queued, Assert.Single(after.PendingInputs));
            Assert.Empty((await State()).Eligible);
            gate.Release();
            await busy;
            await Step(Result);
            Assert.Equal("later", (await store.ReadAsync(_root, Token)).Runs[^2].Input);
        }
        finally { gate.Release(); folder.Delete(true); }
    }
    [Fact]
    public async Task RecoveringParentDoesNotStealLivingChildLease()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("result"));
            using var b = new ScriptedChatClient(Say("independent", gate));
            var store = await DurableRoot(folder.FullName, a, b);
            await Prompt();
            var start = await Next(Start);
            var running = Deliver(start);
            await gate.Entered.WaitAsync(Deadline, Token);
            var child = await store.ReadAsync(start.ToThreadId, Token);
            TaskRunObservation parent;
            await using (var process = new OwnerProcess(folder.FullName, "parent", _root))
            {
                await process.ReadAsync();
                await process.ReleaseAsync();
                Assert.Equal("parent", await process.ReadAsync());
                parent = await _runner.InspectTaskRunAsync(_root, _root, Token);
            }
            await _runner.RecoverTaskRunAsync(parent, Guid.NewGuid(), Token);
            Assert.Equal(child.Thread, (await store.ReadAsync(start.ToThreadId, Token)).Thread);
            gate.Release();
            await running;
            var state = await State();
            Assert.True(state.Paused);
            Assert.Empty(state.Eligible);
            Assert.Equal(DelegationStatus.Completed, Assert.Single(state.Tasks).Status);
            await Read(_runner.DrainAsync(_parent, _root, Token));
            await Step(Result);
            Assert.Single(b.Requests);
        }
        finally { gate.Release(); folder.Delete(true); }
    }

    [Fact]
    public async Task RemoteWorkerTakesUnclaimedDetachedStartAfterLocalStop()
    {
        var folder = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Detach(), Detach());
            using var b = new ScriptedChatClient(Say("first", gate));
            await DurableRoot(folder.FullName, a, b);
            await _runner.SetWakeAsync(_root, new(false, false), Token);
            await using (var worker = new DelegationWorker(_runner, 1))
            {
                await worker.StartAsync(Token);
                await Prompt();
                await gate.Entered.WaitAsync(Deadline, Token);
                await Prompt();
                var stop = worker.StopAsync(Token);
                gate.Release();
                await stop;
            }
            var pending = await Next(Start);
            await using (var remote = new OwnerProcess(folder.FullName, "worker", _root))
            {
                await remote.ReadAsync();
                await remote.ReleaseAsync();
                Assert.Equal("started", await remote.ReadAsync());
                await WaitRemoteAsync(s => s.Pending.Count(x => x.Kind == Result) == 2);
            }
            await DurableRoot(folder.FullName, a, b);
            var state = await State();
            Assert.Single(state.Receipts, r => r.Delivery == pending && r.Status == RunStatus.Completed);
            Assert.Empty(state.Eligible);
            Assert.Equal(2, state.Tasks.Length);
            Assert.Single(b.Requests);
        }
        finally { gate.Release(); folder.Delete(true); }
    }
}
