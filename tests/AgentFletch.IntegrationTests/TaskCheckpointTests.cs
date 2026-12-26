using AgentFletch.Storage.Sqlite;
using AgentFletch.TaskFixture;
using AgentFletch.UnitTests.TestSupport;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    [Theory]
    [InlineData("Executing", false)]
    [InlineData("Executing", true)]
    [InlineData("Pair", false)]
    [InlineData("Pair", true)]
    [InlineData("Checkpoint", false)]
    public async Task ProveToolCheckpointAfterIndependentWrite(string kind, bool unknown)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Assign(), Say("interleaved"), Say("observed"));
            using var b = new ScriptedChatClient();
            var store = await DurableRoot(dir.FullName, a, b);
            await Prompt();
            var start = await Next(Start);
            var executing = kind == "Executing";
            var interrupted = executing || unknown;
            var action = "loss-" + kind + (unknown ? "-unknown" : "");
            TaskRunObservation? observed = null;
            await using (var owner = new OwnerProcess(dir.FullName, action, _root, start.DeliveryId))
            {
                await owner.ReadAsync();
                await owner.ReleaseAsync();
                Assert.Equal("proof", await owner.ReadAsync());
                var before = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
                Assert.Equal(kind switch
                {
                    "Executing" => InvocationStatus.Executing,
                    "Pair" => InvocationStatus.Succeeded,
                    _ => InvocationStatus.Pending
                }, Assert.Single(before.Invocations).Status);
                await Prompt();
                await owner.ReleaseAsync();
                if (interrupted)
                {
                    var write = System.Text.Json.JsonSerializer.Deserialize<SqliteTaskWrite>(await owner.ReadAsync())!;
                    Assert.Equal(unknown ? "unknown" : "True", await owner.ReadAsync());
                    Assert.Equal(before.ChangeSequence, write.ChangeSequence);
                    Assert.Equal(before.RunId, write.Run);
                    Assert.Equal(before.Revision, write.Revision);
                    Assert.True(await store.ProveTaskWriteAsync(write, Token));
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        store.ProveTaskWriteAsync(write with { Revision = write.Revision + 1 }, Token).AsTask());
                    observed = await _runner.InspectTaskRunAsync(_root, start.ToThreadId, Token);
                    Assert.True(observed.ChangeSequence > before.ChangeSequence);
                }
                Assert.Equal(interrupted ? "done 1" : "done 2", await owner.ReadAsync());
            }
            if (observed != null)
            {
                await _runner.RecoverTaskRunAsync(observed, Guid.NewGuid(), Token);
                if (executing) await ClearInterruptedAsync();
            }
            var snapshot = await store.ReadAsync(start.ToThreadId, Token);
            var call = Assert.Single(snapshot.Invocations);
            Assert.Equal(executing ? InvocationStatus.Uncertain : InvocationStatus.Succeeded, call.Status);
            Assert.NotNull(call.Result);
            Assert.Single(snapshot.Messages.Where(m => m.Role == MessageRole.Tool));
            var effects = Path.Combine(dir.FullName, "effects");
            if (executing) Assert.False(File.Exists(effects));
            else Assert.Equal(call.RunId + "/call", Assert.Single(await File.ReadAllLinesAsync(effects, Token)));
            await Step(Result);
            Assert.Empty(await Deliver(start));
            Assert.Empty(b.Requests);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task QueueProofPreservesExactPositionsAcrossLaterWritesAndLostRead()
    {
        var dir = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        var secondGate = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Say("first") with { Barrier = gate },
                Say("again") with { Barrier = secondGate }, Say("steered"));
            using var b = new ScriptedChatClient();
            var fixture = await Intercept(dir.FullName, a, b, new Probe());
            var remote = fixture.Store;
            var fault = new LostResponse();
            fixture.Store = new SqliteAgentStore(remote, fault);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            var running = Prompt();
            await gate.Entered.WaitAsync(Deadline, Token);
            async Task<QueuedInput> Send(string text) =>
                await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.Steering, text, cancellationToken: Token);
            fault.Target = "Enqueue";
            fault.Advance = async () => await remote.EnqueueAsync(_root, "a", QueuedInputKind.FollowUp,
                "later", null, _parent.Limits, Token);
            var first = await Send("first");
            Assert.Equal(0, first.Position);
            fault.Target = "Clear";
            var cleared = await _runner.ClearQueueAsync(_root, Token);
            Assert.Equal([0L, 1L], cleared.Select(q => q.Position));
            Assert.Equal(first, cleared[0]);
            fault.Target = "Enqueue";
            fault.FailRead = true;
            var error = await Assert.ThrowsAsync<SqliteTaskWriteException>(() => Send("third"));
            Assert.Null(error.Committed);
            Assert.True(await remote.ProveTaskWriteAsync(error.Write, Token));
            fault.FailRead = false;
            // Independent readback does not lift the local fence.
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearQueueAsync(_root, Token).AsTask());
            gate.Release();
            Assert.Equal(RunStatus.Completed, (await running).Run.Status);
            Assert.Single(a.Requests);
            await _runner.ReconcileTaskDispatchAsync(Token);
            var pending = await _runner.ClearQueueAsync(_root, Token);
            Assert.Equal([2L, 3L, 4L], pending.Select(q => q.Position));
            Assert.Equal(["later", "third", "later"], pending.Select(q => q.Text));
            running = Prompt("continue");
            await secondGate.Entered.WaitAsync(Deadline, Token);
            Assert.Equal(5, (await Send("steer once")).Position);
            fault.Target = "Steer";
            fault.Advance = async () =>
            {
                await remote.EnqueueAsync(_root, "a", QueuedInputKind.FollowUp, "later", null, _parent.Limits, Token);
                Assert.Equal(6, Assert.Single(await remote.ClearQueueAsync(_root, Token)).Position);
            };
            secondGate.Release();
            Assert.Equal(RunStatus.Completed, (await running).Run.Status);
            Assert.Equal(4, fault.Proofs);
            var snapshot = await remote.ReadAsync(_root, Token);
            Assert.Empty(snapshot.PendingInputs);
            Assert.Equal(["go", "first", "continue", "again", "steer once", "steered"],
                snapshot.Messages.Select(m => Assert.IsType<TextBlock>(Assert.Single(m.Content)).Text));
            Assert.Equal(3, a.Requests.Length);
        }
        finally { gate.Release(); secondGate.Release(); dir.Delete(true); }
    }

    [Theory]
    [InlineData(QueuedInputKind.FollowUp, false, false)]
    [InlineData(QueuedInputKind.Steering, false, false)]
    [InlineData(QueuedInputKind.FollowUp, true, false)]
    [InlineData(QueuedInputKind.Steering, false, true)]
    public async Task UnknownQueueWriteParksInputUntilReconciliation(QueuedInputKind kind, bool clear, bool slowProof)
    {
        var dir = Directory.CreateTempSubdirectory();
        var gate = new ChatBarrier();
        var proof = new ChatBarrier();
        try
        {
            using var a = new ScriptedChatClient(Say("first") with { Barrier = gate }, Say("second"));
            using var b = new ScriptedChatClient();
            var fixture = await Intercept(dir.FullName, a, b, new Probe());
            var remote = fixture.Store;
            var fault = new LostResponse { Target = clear ? "Clear" : "Enqueue", FailRead = true };
            fixture.Store = new SqliteAgentStore(remote, fault);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            var first = Prompt();
            await gate.Entered.WaitAsync(Deadline, Token);
            SqliteTaskWriteException error;
            if (clear)
            {
                await _runner.EnqueueAsync(_parent, _root, kind, "cancelled", cancellationToken: Token);
                fault.Advance = async () => await remote.EnqueueAsync(_root, "a", kind,
                    "queued", "command", _parent.Limits, Token);
                error = await Assert.ThrowsAsync<SqliteTaskWriteException>(() => _runner.ClearQueueAsync(_root, Token).AsTask());
            }
            else
            {
                if (slowProof)
                    fault.Advance = () => proof.WaitAsync(Token);
                var enqueue = _runner.EnqueueAsync(_parent, _root, kind, "queued", "command", Token).AsTask();
                if (slowProof)
                {
                    await proof.Entered.WaitAsync(Deadline, Token);
                    gate.Release();
                    Assert.Equal(RunStatus.Completed, (await first.WaitAsync(Deadline, Token)).Run.Status);
                    Assert.Single(a.Requests);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ReconcileTaskDispatchAsync(Token).AsTask());
                    proof.Release();
                }
                error = await Assert.ThrowsAsync<SqliteTaskWriteException>(() => enqueue);
            }
            Assert.Null(error.Committed);
            gate.Release();
            Assert.Equal(RunStatus.Completed, (await first).Run.Status);
            Assert.Single(a.Requests);
            var snapshot = await remote.ReadAsync(_root, Token);
            Assert.Null(snapshot.Thread.ActiveRunId);
            Assert.Equal(RunStatus.Completed, Assert.Single(snapshot.Runs).Status);
            var pending = Assert.Single(snapshot.PendingInputs);
            Assert.Equal(new QueuedInput(clear ? 1 : 0, kind, "queued", "command"), pending);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Read(_runner.DrainAsync(_parent, _root, Token)));
            var waiting = _runner.WaitForHostWorkAsync(_root, Token).AsTask();
            Assert.False(waiting.IsCompleted);
            fault.FailNextBarrier = true;
            await Assert.ThrowsAsync<IOException>(() => _runner.ReconcileTaskDispatchAsync(Token).AsTask());
            Assert.False(waiting.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt());
            Assert.Equal(pending, Assert.Single((await remote.ReadAsync(_root, Token)).PendingInputs));
            await _runner.ReconcileTaskDispatchAsync(Token);
            await waiting.WaitAsync(Deadline, Token);
            await Read(_runner.DrainAsync(_parent, _root, Token));
            var final = await remote.ReadAsync(_root, Token);
            Assert.Equal(2, final.Runs.Length);
            Assert.Equal("queued", final.Runs.Last().Input);
            Assert.Empty(final.PendingInputs);
            Assert.Equal(2, a.Requests.Length);
            Assert.True(await remote.ProveTaskWriteAsync(error.Write, Token));
        }
        finally { proof.Release(); gate.Release(); dir.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ToolBoundaryCannotBypassSteeringDuringFollowUpProof(bool fail, bool cancel)
    {
        var dir = Directory.CreateTempSubdirectory();
        var tool = new ChatBarrier();
        var proof = new ChatBarrier();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        try
        {
            var paired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            List<string> authorized = [];
            List<string> modeled = [];
            var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
            {
                authorized.Add(ctx.Input);
                next();
                return default;
            }], model: [(ctx, next, _) =>
            {
                modeled.Add(ctx.Run.Input);
                if (modeled.Count > 1) nextModel.TrySetResult();
                next();
                return default;
            }], tool: [(_, next, _) =>
            {
                next(after: (_, _) => { paired.TrySetResult(); return default; });
                return default;
            }]);
            using var a = new ScriptedChatClient(Effect(), Say("steered"), Say("followed"));
            using var b = new ScriptedChatClient();
            var probe = new Probe(tool);
            _parent = new("a", "", a, [probe], middleware: middleware);
            var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b))]);
            var remote = await SqliteAgentStore.OpenAsync(dir.FullName, Token);
            var fault = new LostResponse();
            var store = new SqliteAgentStore(remote, fault);
            _runner = AgentRunner.CreateDelegating(store, registry, [new("a", "b")], [new("a", "b")]);
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;

            var stream = Read(_runner.StreamAsync(_parent, _root, "go", caller.Token));
            await tool.Entered.WaitAsync(Deadline, Token);
            var steering = await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.Steering, "A", "one", Token);
            Assert.Equal(0, steering.Position);
            fault.Target = "Enqueue";
            fault.Advance = () => proof.WaitAsync(Token);
            fault.FailRead = fail;
            var follow = _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "B", "two", Token).AsTask();
            await proof.Entered.WaitAsync(Deadline, Token);
            tool.Release();
            await paired.Task.WaitAsync(Deadline, Token);
            var pending = (await remote.ReadAsync(_root, Token)).PendingInputs;
            Assert.Equal([steering, new QueuedInput(1, QueuedInputKind.FollowUp, "B", "two")], pending);
            // Observe the gap after the successful tool pair and before proof.
            await Assert.ThrowsAsync<TimeoutException>(() => nextModel.Task.WaitAsync(TimeSpan.FromMilliseconds(250), Token));
            Assert.False(stream.IsCompleted);
            if (cancel)
            {
                await caller.CancelAsync();
                await stream.WaitAsync(Deadline, Token);
            }
            proof.Release();
            if (fail)
            {
                var error = await Assert.ThrowsAsync<SqliteTaskWriteException>(() => follow);
                Assert.Null(error.Committed);
            }
            else Assert.Equal(pending[1], await follow);
            var events = await stream.WaitAsync(Deadline, Token);
            var owner = events.OfType<RunEnded>().First().Result.Run;
            Assert.Equal(cancel ? RunStatus.Cancelled : fail ? RunStatus.Interrupted : RunStatus.Completed, owner.Status);
            var before = await remote.ReadAsync(_root, Token);
            Assert.Null(before.Thread.ActiveRunId);
            Assert.Equal(InvocationStatus.Succeeded, Assert.Single(before.Invocations).Status);
            if (fail || cancel)
            {
                Assert.Single(a.Requests);
                Assert.Equal(["go"], authorized);
                Assert.Equal(pending.ToArray(), before.PendingInputs.ToArray());
                Assert.True((await State()).Paused);
                if (fail)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => Read(_runner.DrainAsync(_parent, _root, Token)));
                    await _runner.ReconcileTaskDispatchAsync(Token);
                }
                await Read(_runner.DrainAsync(_parent, _root, Token));
            }
            else Assert.Equal(2, owner.ModelCalls);
            var final = await remote.ReadAsync(_root, Token);
            Assert.Empty(final.PendingInputs);
            Assert.Equal(["go", "A", "B"], authorized);
            Assert.Equal(authorized, modeled);
            Assert.Equal(["go", "A", "B"], a.Requests.Select(r => r.Messages.Last().Text));
            Assert.Equal(1, probe.Count);
            Assert.Equal(1, fault.Proofs);
        }
        finally { tool.Release(); proof.Release(); dir.Delete(true); }
    }
}
