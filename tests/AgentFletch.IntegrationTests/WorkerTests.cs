using Microsoft.Extensions.AI;
using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using static AgentFletch.DeliveryKind;
using static AgentFletch.DelegationStatus;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private static ChatScript Detach(int count = 0) => Assign(count: count, control: "detach_task");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private async Task<DelegationWorker> Workers(AgentDefinition parent, AgentDefinition child,
        int parallel = 2, LinkedLimits? limits = null, AgentDefinition? nested = null)
    {
        _parent = parent;
        var registry = nested == null
            ? new AgentRegistry([new(parent, ["b"]), new(child)])
            : new AgentRegistry([new(parent, ["b"]), new(child, ["c"]), new(nested)]);
        _runner = AgentRunner.CreateDelegating(_store, registry,
            nested == null ? [new("a", "b")] : [new("a", "b"), new("b", "c")],
            [new("a", "b", 1)], limits, [new("a", "b")]);
        _root = (await _runner.CreateThreadAsync("a", Token)).Id;
        var worker = new DelegationWorker(_runner, parallel);
        await worker.StartAsync(Token);
        return worker;
    }

    // Use the same edge as the dispatcher to wait for commits without polling.
    private async Task<LinkedState> Until(Func<LinkedState, bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Deadline);
        while (true)
        {
            Task signal;
            lock (_runner.Dispatch.Gate)
                signal = _runner.Dispatch.Signal.Wait;
            var state = await State();
            if (ready(state))
                return state;
            await signal.WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task WorkerResultsSerializeBehindParentAndHumanDrain()
    {
        var one = new ChatBarrier();
        var two = new ChatBarrier();
        var lead = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Detach(), Say("working", lead), Say("followed"),
            Say("first"), Say("second"));
        using var b = new ScriptedChatClient(Say("one", one), Say("two", two));
        await using var worker = await Workers(new("a", "", a), new("b", "", b));
        var first = (await Prompt()).DetachedTaskId!.Value;
        await one.Entered.WaitAsync(Deadline, Token);
        var stream = await Read(_runner.StreamAsync(_parent, _root, "another", Token));
        var second = Assert.IsType<RunEnded>(stream[^1]).Result.DetachedTaskId!.Value;
        await two.Entered.WaitAsync(Deadline, Token);
        Assert.NotEqual(first, second);
        Assert.All(b.Requests, r => Assert.Equal(new AgentIdentity("b", "b").Compose(""), Assert.Single(r.Messages, m => m.Role == ChatRole.System).Text));
        var busy = Prompt("independent");
        await lead.Entered.WaitAsync(Deadline, Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "follow", cancellationToken: Token);
        one.Release();
        two.Release();
        var pending = await Until(s => s.Pending.Length == 2 && s.Pending.All(d => d.Kind == Result));
        Assert.Empty(pending.Eligible);
        Assert.Equal(3, a.Requests.Length);
        Assert.Equal(2, pending.Tasks.Select(t => t.Link.ChildThreadId).Distinct().Count());
        lead.Release();
        await busy;
        var done = await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
        var wakes = done.Receipts.Where(r => r.Delivery.Kind == Result).ToArray();
        Assert.Equal(pending.Pending, wakes.Select(r => r.Delivery));
        Assert.Empty(await Deliver(wakes[0].Delivery));
        var root = await _store.ReadAsync(_root, Token);
        Assert.Equal("follow", root.Runs[3].Input);
        Assert.Equal(wakes.Select(r => r.RunId), root.Runs.Skip(4).Select(r => r.Id));
        Assert.Null(root.Thread.ActiveRunId);
        Assert.Equal(2, b.Requests.Length);
    }

    [Fact]
    public async Task WorkerWakeHandsPureLinkedAndQueuedWorkBackToHost()
    {
        var wake = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Assign() with { Barrier = wake }, Say("followed"), Say("done"));
        using var b = new ScriptedChatClient(Say("detached"), Say("linked"));
        using var spans = new SettlementSpans();
        var policy = new AgentMiddleware { Telemetry = new(_ => { }) { EnableDiagnostics = true } };
        await using var worker = await Workers(new("a", "", a, middleware: policy), new("b", "", b, middleware: policy));
        var waiting = _runner.WaitForHostWorkAsync(_root, Token).AsTask();
        await Prompt();
        await wake.Entered.WaitAsync(Deadline, Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "follow", cancellationToken: Token);
        Assert.False(waiting.IsCompleted);
        wake.Release();
        var work = await waiting.WaitAsync(Deadline, Token);
        for (int i = 0; i < 2; i++)
        {
            if (work.DeliveryId is Guid id)
                await Read(_runner.DeliverAsync(_root, id, Token));
            else
                await Read(_runner.DrainReadyAsync(_parent, _root, Token));
            work = await _runner.WaitForHostWorkAsync(_root, Token).AsTask().WaitAsync(Deadline, Token);
        }
        Assert.Equal((await Next(Result)).DeliveryId, work.DeliveryId);
        await Step(Result);
        Assert.Empty((await State()).Pending);
        Assert.Equal(2, b.Requests.Length);
        using var cancelled = new CancellationTokenSource();
        var idle = _runner.WaitForHostWorkAsync(_root, cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle);
        await worker.StopAsync(Token);
        var deliveries = (await State()).Receipts;
        Assert.Equal(4, deliveries.Length);
        foreach (var receipt in deliveries)
        {
            var span = spans.Single(receipt.RunId);
            Assert.Equal(receipt.Delivery.TaskId.ToString(), span.GetTagItem("task.id"));
            Assert.Equal(receipt.Delivery.DeliveryId.ToString(), span.GetTagItem("delivery.id"));
            Assert.Equal(receipt.Delivery.ToThreadId.ToString(), span.GetTagItem("thread.id"));
        }
    }

    [Fact]
    public async Task WorkerDisabledResultsKeepCapacityAndRequestedWakeKeepsPriority()
    {
        using var a = new ScriptedChatClient(Say("private"), Detach(1), Detach(), Say("reject"), Say("wake"), Detach());
        using var b = new ScriptedChatClient(Say("retained"), Say("next"));
        await using var worker = await Workers(new("a", "", a), new("b", "", b), limits: new(MaxOpenTasks: 1));
        await _runner.SetWakeAsync(_root, new(false, false), Token);
        await Prompt("history");
        var task = (await Prompt()).DetachedTaskId!.Value;
        var held = await Until(s => s.Pending.Any(d => d.Kind == Result));
        var item = Assert.Single(held.Pending);
        Assert.Empty(held.Eligible);
        Assert.Equal("retained", (await _runner.GetDetachedAsync(_root, task, Token)).Outcome!.Text);
        Assert.Contains("private", string.Join(" ", b.Requests[0].Messages.Select(m => m.Text)));
        Assert.Null((await Prompt()).DetachedTaskId);
        Assert.Single((await State()).Tasks);
        Assert.DoesNotContain(a.Requests[2].Options?.Tools ?? [], t => t.Name == "detach_task");
        await worker.StopAsync(Token);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        Assert.True(await _runner.RequestWakeAsync(_root, item.DeliveryId, Token));
        Assert.False(await _runner.RequestWakeAsync(_root, item.DeliveryId, Token));
        await _runner.SetWakeAsync(_root, new(), Token);
        await _runner.SetWakeAsync(_root, new(false), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt("loser"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Deliver(item));
        await worker.StartAsync(Token);
        await Until(s => s.Receipts.Any(r => r.Delivery == item && r.Status == RunStatus.Completed));
        Assert.False(await _runner.RequestWakeAsync(_root, item.DeliveryId, Token));
        Assert.NotNull((await Prompt()).DetachedTaskId);
        Assert.DoesNotContain((await _store.ReadAsync(_root, Token)).Runs, r => r.Input == "loser");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerAnswerSurvivesStopAndRetirement(bool cancel)
    {
        var reply = new Dictionary<string, object?>();
        using var a = new ScriptedChatClient(Detach(), Say("relay"), Reply(reply), Say("finished"));
        using var b = new ScriptedChatClient(Ask(), Say("resolved"));
        await using var worker = await Workers(new("a", "", a), new("b", "", b));
        await _runner.SetWakeAsync(_root, new(Clarification: false), Token);
        var id = (await Prompt()).DetachedTaskId!.Value;
        var held = await Until(s => s.Pending.Any(d => d.Kind == Question));
        Assert.Empty(held.Eligible);
        var q = Assert.Single(held.Pending);
        var child = held.Tasks[0].Link.ChildThreadId;
        var view = await _runner.ObserveAsync(_root, id, child, Token);
        Assert.Equal(q.QuestionId, (await view.ReadAsync(Token)).OpenQuestion!.QuestionId);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _runner.ObserveAsync(_root, id, _root, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RunAsync(_parent, child, "direct", Token));
        await _runner.SetWakeAsync(_root, new(), Token);
        await Until(s => s.Receipts.Any(r => r.Delivery == q && r.Status == RunStatus.Completed));
        await worker.StopAsync(Token);
        Address(reply, q);
        var answering = await Prompt("file B");
        var answer = await Next(Answer);
        if (cancel)
        {
            Assert.True(await _runner.CancelDetachedAsync(_root, id, Token));
            Assert.False(await _runner.CancelDetachedAsync(_root, id, Token));
            Assert.Contains(answer.DeliveryId, (await _store.ReadTasksAsync(_root, Token)).RetiredDeliveries);
        }
        await worker.StartAsync(Token);
        var done = await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
        var archive = ((IAtomicTaskStore)_store).Load(_root).Answered[q.QuestionId!.Value];
        Assert.Equal(q.Text, archive.Question.Text);
        Assert.Equal(answering.Run.Id, archive.ParentRunId);
        Assert.Equal(q.DeliveryId, archive.QuestionDeliveryId);
        Assert.Equal(answer, archive.Answer);
        Assert.Equal("file B", archive.Answer.Text);
        Assert.Equal(cancel ? Cancelled : Completed, (await view.ReadAsync(Token)).Status);
        Assert.Equal(cancel ? 1 : 2, b.Requests.Length);
        Assert.Equal(cancel ? 0 : 1, done.Receipts.Count(r => r.Delivery == answer));
        Assert.Equal(child, answer.ToThreadId);
        Assert.Empty(await Deliver(answer));
    }

    [Fact]
    public async Task WorkerAbortAndCancelLeaveIndependentSiblingAndQueuePaused()
    {
        var first = new ChatBarrier();
        var second = new ChatBarrier();
        var busy = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Detach(), Say("busy", busy), Say("resume"), Say("one"), Say("two"));
        using var b = new ScriptedChatClient(Say("first", first), Say("second", second));
        await using var worker = await Workers(new("a", "", a), new("b", "", b));
        var cancel = (await Prompt()).DetachedTaskId!.Value;
        await first.Entered.WaitAsync(Deadline, Token);
        var keep = (await Prompt()).DetachedTaskId!.Value;
        await second.Entered.WaitAsync(Deadline, Token);
        var parent = Prompt();
        await busy.Entered.WaitAsync(Deadline, Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "queued", cancellationToken: Token);
        Assert.True(await _runner.AbortLinkedAsync(_root, Token));
        Assert.Equal(RunStatus.Cancelled, (await parent).Run.Status);
        Assert.All((await State()).Tasks, row => Assert.Equal(Running, row.Status));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _runner.CancelLinkedAsync(_root, cancel, Token));
        Assert.True(await _runner.CancelDetachedAsync(_root, cancel, Token));
        await Until(s => s.Tasks[0].Status == Cancelled);
        Assert.Equal(Running, (await _runner.GetDetachedAsync(_root, keep, Token)).Status);
        second.Release();
        var paused = await Until(s => s.Tasks[1].Status == Completed);
        Assert.True(paused.Paused);
        Assert.Empty(paused.Eligible);
        Assert.Empty(await Read(_runner.DrainReadyAsync(_parent, _root, Token)));
        Assert.Single((await _store.ReadAsync(_root, Token)).PendingInputs);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
        Assert.Equal("queued", (await _store.ReadAsync(_root, Token)).Runs[3].Input);
    }

    [Fact]
    public async Task WorkerDeniedQuestionCannotRestartFromKnownIds()
    {
        var reply = new Dictionary<string, object?>();
        using var a = new ScriptedChatClient(Detach(), Reply(reply), Say("rejected"));
        using var b = new ScriptedChatClient(Ask("sensitive"));
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            if (ctx.DeliveryId == null)
                next();
            return default;
        }]);
        await using var worker = await Workers(new("a", "", a, middleware: middleware), new("b", "", b));
        await Prompt();
        var failed = await Until(s => s.Paused);
        var receipt = Assert.Single(failed.Receipts, r => r.Delivery.Kind == Question);
        Assert.Equal(RunFailure.Rejected, receipt.Failure);
        Assert.DoesNotContain(receipt.Delivery.DeliveryId, (await _store.ReadTasksAsync(_root, Token)).AuthorizedDeliveries);
        Address(reply, receipt.Delivery);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Prompt($"answer {receipt.Delivery.TaskId} {receipt.Delivery.QuestionId}");
        Assert.DoesNotContain(a.Requests[1].Messages, m => m.Text.Contains("sensitive"));
        Assert.DoesNotContain(a.Requests[1].Options?.Tools ?? [], t => t.Name == "answer_child");
        Assert.Single(b.Requests);
        Assert.Empty((await State()).Pending);
        Assert.Equal(WaitingForParent, (await State()).Tasks[0].Status);
    }

    [Fact]
    public async Task WorkerStopFencesLatePublicationEvenAfterRestart()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach());
        using var b = new ScriptedChatClient();
        var middleware = new AgentMiddleware(run: [(_, next, _) =>
        {
            next((_, _) => new ValueTask(gate.WaitAsync(Token)));
            return default;
        }]);
        await using var worker = await Workers(new("a", "", a, middleware: middleware), new("b", "", b));
        var late = Prompt();
        await gate.Entered.WaitAsync(Deadline, Token);
        await worker.StopAsync(Token);
        await worker.StartAsync(Token);
        gate.Release();
        Assert.Equal(RunFailure.Rejected, (await late).Run.Failure);
        Assert.Empty((await State()).Tasks);
        Assert.Empty(b.Requests);
    }

    [Fact]
    public async Task WorkerBoundAndDisposeFenceAcrossRoots()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Detach(), Say("wake"), Say("wake"));
        using var b = new ScriptedChatClient(Say("first", gate), Say("second"));
        var worker = await Workers(new("a", "", a), new("b", "", b), parallel: 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync(Token).AsTask());
        var id = (await Prompt()).DetachedTaskId!.Value;
        await gate.Entered.WaitAsync(Deadline, Token);
        var other = (await _runner.CreateThreadAsync("a", Token)).Id;
        var next = await _runner.RunAsync(_parent, other, "other", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _runner.GetDetachedAsync(other, id, Token));
        Assert.Single(b.Requests);
        var disposing = worker.DisposeAsync().AsTask();
        try
        {
            Assert.False(disposing.IsCompleted);
            Assert.Equal(WorkerState.Stopping, worker.State);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.StartAsync(Token).AsTask());
            Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
            using var wait = new CancellationTokenSource();
            wait.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.StopAsync(wait.Token).AsTask());
            Assert.Equal(Ready, (await _runner.GetDetachedAsync(other, next.DetachedTaskId!.Value, Token)).Status);
        }
        finally { gate.Release(); }
        await disposing.WaitAsync(Deadline, Token);
        await worker.DisposeAsync();
        Assert.Equal(WorkerState.Disposed, worker.State);
        Assert.Single(b.Requests);
        await using var replacement = new DelegationWorker(_runner, 1);
        await replacement.StartAsync(Token);
        await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
        await Until(_ => b.Requests.Length == 2);
        await replacement.StopAsync(Token);
        Assert.Equal(Completed, (await _runner.GetDetachedAsync(other, next.DetachedTaskId!.Value, Token)).Status);
    }

    [Fact]
    public async Task WorkerNestedDeliveryAndHandoffShareRunner()
    {
        using var a = new ScriptedChatClient(Detach(), Say("wake"), Assign(control: "transfer_to_agent"));
        using var b = new ScriptedChatClient(Assign(target: "c"), Say("synthesis"), Say("transferred"));
        using var c = new ScriptedChatClient(Say("leaf"));
        await using var worker = await Workers(new("a", "", a), new("b", "", b), parallel: 1,
            limits: new(MaxDepth: 2), nested: new("c", "", c));
        var task = (await Prompt()).DetachedTaskId;
        var state = await Until(s => s.Receipts.Any(r => r.Delivery.ToThreadId == _root && r.Status == RunStatus.Completed));
        Assert.Equal(task, state.Tasks[1].Link.ParentTaskId);
        Assert.Equal(DelegationMode.Linked, state.Tasks[1].Link.Mode);
        Assert.Equal("synthesis", state.Tasks[0].Outcome!.Text);
        Assert.DoesNotContain(b.Requests[0].Options?.Tools ?? [], t => t.Name == "detach_task");
        var handoff = await _runner.CreateHandoffRootAsync("a", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _runner.ReadLinkedAsync(handoff.Id, Token));
        var result = await _runner.RunAsync(_parent, handoff.Id, "transfer", Token);
        Assert.NotNull(result.Run.ContinuationOf);
        Assert.Equal("b", (await _store.ReadAsync(handoff.Id, Token)).Thread.AgentId);
        Assert.DoesNotContain(a.Requests[^1].Options?.Tools ?? [], t => t.Name == "detach_task");
    }

    [Fact]
    public async Task WorkerUncertainEffectClosesAdmissionAndBlocksReplacement()
    {
        var gate = new ChatBarrier();
        var probe = new Probe(gate);
        using var a = new ScriptedChatClient(Detach(), Detach());
        using var b = new ScriptedChatClient(Effect());
        var after = new ChatBarrier();
        var middleware = new AgentMiddleware(tool: [(_, next, _) =>
        {
            next(after: (_, _) => new ValueTask(after.WaitAsync(Token)));
            return default;
        }]);
        var worker = await Workers(new("a", "", a), new("b", "", b, [probe], middleware: middleware), parallel: 1);
        var first = (await Prompt()).DetachedTaskId!.Value;
        await gate.Entered.WaitAsync(Deadline, Token);
        try
        {
            await Prompt();
            Assert.True(await _runner.CancelDetachedAsync(_root, first, Token));
            Assert.False(worker.Completion.IsCompleted);
        }
        finally { gate.Release(); }
        await after.Entered.WaitAsync(Deadline, Token);
        try
        {
            Assert.Equal(WorkerState.Stopping, worker.State);
            Assert.False(worker.Completion.IsCompleted);
        }
        finally { after.Release(); }
        var report = await worker.Completion.WaitAsync(Deadline, Token);
        var state = await State();
        Assert.Equal(Assert.Single(state.Receipts).RunId, Assert.Single(report.UnresolvedRunIds));
        Assert.Equal(Interrupted, state.Tasks[0].Status);
        Assert.Equal(Ready, state.Tasks[1].Status);
        Assert.Equal(1, probe.Count);
        Assert.Equal(WorkerState.Faulted, worker.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.DisposeAsync().AsTask());
        Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
    }

    // Fail one real store call before or after the adapter commits. All other
    // methods use the ordinary in-memory provider, including lease inspection.
    public class FaultingStore : System.Reflection.DispatchProxy
    {
        public InMemoryAgentStore Store { get; set; } = null!;
        public int FailClaim { get; set; }
        public bool After { get; set; }
        internal Func<TaskChange, bool>? FailWrite { get; set; }
        internal TaskChange? FailedWrite { get; private set; }
        internal TaskSignals? Signals { get; private set; }
        public bool FailLoad { get; set; }
        private int _claims;

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (FailLoad && FailedWrite != null && targetMethod!.Name == nameof(IAtomicTaskStore.Load))
                throw new IOException("reconciliation unavailable");
            bool fail = false;
            if (args is [TaskChange change, TaskSignals signals])
            {
                Signals = signals;
                fail = FailedWrite == null && (FailWrite?.Invoke(change) ??
                    (change.Claim?.Run.DeliveryId != null && ++_claims == FailClaim));
                if (fail)
                    FailedWrite = change;
            }
            if (fail && !After)
                throw new IOException("private provider error");
            var result = targetMethod!.Invoke(Store, args);
            if (fail)
                throw new IOException("private provider error");
            return result;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WorkerAdmissionFailureRetainsReceiptsAndConcurrentQuarantine(bool after, bool concurrent)
    {
        var gate = new ChatBarrier();
        var probe = new Probe(gate);
        using var a = new ScriptedChatClient(Detach(), Detach());
        using var b = new ScriptedChatClient(Effect());
        var port = System.Reflection.DispatchProxy.Create<IAtomicTaskStore, FaultingStore>();
        var proxy = (FaultingStore)port;
        proxy.Store = _store;
        proxy.FailClaim = concurrent ? 2 : 1;
        proxy.After = after;
        _parent = new("a", "", a);
        var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b, [probe]))]);
        _runner = AgentRunner.CreateDelegating(port, registry, [], [new("a", "b")]);
        _root = (await _runner.CreateThreadAsync("a", Token)).Id;
        var worker = new DelegationWorker(_runner, 2);
        await worker.StartAsync(Token);
        try
        {
            if (concurrent)
            {
                var running = (await Prompt()).DetachedTaskId!.Value;
                await gate.Entered.WaitAsync(Deadline, Token);
                Assert.True(await _runner.CancelDetachedAsync(_root, running, Token));
            }
            await Prompt();
            if (concurrent)
            {
                await Until(_ => worker.State == WorkerState.Stopping);
                Assert.False(worker.Completion.IsCompleted);
            }
        }
        finally { gate.Release(); }
        var fault = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
        Assert.Null(fault.InnerException);
        Assert.DoesNotContain("private", fault.Message);
        Assert.Same(fault, await Assert.ThrowsAsync<WorkerFaultException>(() => worker.StopAsync(Token).AsTask()));
        Assert.Same(fault, await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask()));
        var state = await _store.ReadTasksAsync(_root, Token);
        Assert.Equal(state.Tree.Receipts.Select(r => r.RunId).Order(), fault.Report.UnresolvedRunIds);
        Assert.Equal((after ? 1 : 0) + (concurrent ? 1 : 0), state.Tree.Receipts.Length);
        Assert.Equal(after ? 0 : 1, state.Tree.Pending.Count(d => d.Kind == Start));
        Assert.Equal(concurrent ? 1 : 0, probe.Count);
        if (after || concurrent)
            Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
    }

    [Fact]
    public async Task WorkerAnswerOvertakesDeferredDescendantThenResynthesizes()
    {
        Dictionary<string, object?> upstream = [];
        using var a = new ScriptedChatClient(Detach(), Reply(upstream), Say("done"));
        using var b = new ScriptedChatClient(Assign(true, "c"), Ask(), Say("early"), Say("synthesis"));
        using var c = new ScriptedChatClient(Say("leaf"));
        await using var worker = await Workers(new("a", "", a), new("b", "", b), parallel: 1,
            limits: new(MaxDepth: 2), nested: new("c", "", c));
        await _runner.SetWakeAsync(_root, new(Clarification: false), Token);
        await Prompt();
        var parked = await Until(s => s.Pending.Any(d => d.Kind == Question) && s.Pending.Any(d => d.Kind == Result));
        Assert.Empty(parked.Eligible);
        var deferred = parked.Pending.Single(d => d.Kind == Result);
        Address(upstream, parked.Pending.Single(d => d.Kind == Question));
        await _runner.SetWakeAsync(_root, new(), Token);
        var done = await Until(s => s.Receipts.Any(r => r.Delivery.ToThreadId == _root &&
            r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
        var delivered = done.Receipts.Where(r => r.Delivery.ToThreadId == deferred.ToThreadId).Select(r => r.Delivery).ToArray();
        Assert.Equal([Start, ContinueParent, Answer, Result], delivered.Select(d => d.Kind));
        Assert.True(delivered[2].Position > deferred.Position);
        Assert.Equal("synthesis", done.Tasks[0].Outcome!.Text);
    }

    [Fact]
    public async Task WorkerAuthorizedSiblingCannotAuthorizeRewrittenDeniedAnswer()
    {
        Dictionary<string, object?> denied = [], allowed = [];
        using var a = new ScriptedChatClient(Detach(), Detach(), Say("relay"), Reply(allowed), Say("rejected"));
        using var b = new ScriptedChatClient(Ask("one"), Ask("two"));
        int deliveries = 0;
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            if (ctx.DeliveryId == null || ++deliveries > 1)
                next();
            return default;
        }], tool: [(ctx, next, _) =>
        {
            if (ctx.Call.Name == "answer_child")
                next(System.Text.Json.JsonSerializer.SerializeToElement(denied));
            else
                next();
            return default;
        }]);
        await using var worker = await Workers(new("a", "", a, middleware: middleware), new("b", "", b));
        await Prompt();
        var state = await Until(s => s.Paused);
        Address(denied, state.Receipts.Single(r => r.Delivery.Kind == Question).Delivery);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Prompt();
        state = await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Question && r.Status == RunStatus.Completed));
        Address(allowed, state.Receipts.Single(r => r.Delivery.Kind == Question && r.Status == RunStatus.Completed).Delivery);
        await Prompt("reply");
        Assert.Contains(a.Requests[3].Options!.Tools!, t => t.Name == "answer_child");
        Assert.Equal(InvocationStatus.Rejected, (await _store.ReadAsync(_root, Token)).Invocations[^1].Status);
        Assert.All((await State()).Tasks, t => Assert.Equal(WaitingForParent, t.Status));
        Assert.Empty((await State()).Pending);
        Assert.Equal(2, b.Requests.Length);
    }

    [Fact]
    public async Task WorkerDetachRequiresExplicitRouteAndStrictControl()
    {
        var probe = new Probe();
        using var a = new ScriptedChatClient(Assign(true, control: "detach_task"), Say("flag"),
            Assign(target: "a", control: "detach_task"), Say("route"), Detach(2), Say("history"),
            Assign(mixed: true, control: "detach_task"), Say("finished"));
        using var b = new ScriptedChatClient();
        _parent = new("a", "", a, [probe]);
        var child = new AgentDefinition("b", "", b);
        var denied = new AgentRegistry([new(_parent), new(child)]);
        Assert.Throws<ArgumentException>(() => AgentRunner.CreateDelegating(_store, denied, [], [new("a", "b")]));
        var linked = AgentRunner.CreateLinked(_store, denied, []);
        Assert.Throws<InvalidOperationException>(() => new DelegationWorker(linked));
        await using var worker = await Workers(_parent, child);
        for (int i = 0; i < 4; i++)
            Assert.Equal(RunStatus.Completed, (await Prompt()).Run.Status);
        Assert.Empty((await State()).Tasks);
        Assert.Empty(b.Requests);
        Assert.Equal(0, probe.Count);
        var calls = (await _store.ReadAsync(_root, Token)).Invocations;
        Assert.Equal(5, calls.Length);
        Assert.All(calls, call => Assert.Equal(InvocationStatus.Rejected, call.Status));
    }

    [Fact]
    public async Task WorkerAbortDuringWakeCancelsOnlyAttachedLink()
    {
        var wake = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(), Detach(), Say("relay", wake), Say("cancelled"), Say("done"));
        using var b = new ScriptedChatClient(Ask());
        await using var worker = await Workers(new("a", "", a), new("b", "", b));
        await Prompt();
        var linkedStart = await Next(Start);
        var id = (await Prompt()).DetachedTaskId!.Value;
        await wake.Entered.WaitAsync(Deadline, Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.Steering, "pending", cancellationToken: Token);
        Assert.True(await _runner.AbortLinkedAsync(_root, Token));
        var state = await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Question && r.Status == RunStatus.Cancelled));
        Assert.True(state.Paused);
        Assert.Equal(Cancelled, state.Tasks[0].Status);
        Assert.Empty(await Deliver(linkedStart));
        Assert.Equal(WaitingForParent, (await _runner.GetDetachedAsync(_root, id, Token)).Status);
        Assert.Single(await _runner.ClearQueueAsync(_root, Token));
        Assert.True((await State()).Paused);
        Assert.True(await _runner.CancelDetachedAsync(_root, id, Token));
        await Read(_runner.DrainAsync(_parent, _root, Token));
        var linkedResult = await Next(Result);
        Assert.Equal(linkedStart.TaskId, linkedResult.TaskId);
        await Deliver(linkedResult);
        await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
        Assert.Single(b.Requests);
    }

    [Fact]
    public async Task WorkerCancelBeforeStartAndReenableCompletionOnce()
    {
        var gate = new ChatBarrier();
        var wake = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Detach(), Say("first", wake), Say("second"));
        using var b = new ScriptedChatClient(Say("first", gate));
        await using var worker = await Workers(new("a", "", a), new("b", "", b), parallel: 1);
        await _runner.SetWakeAsync(_root, new(false), Token);
        await Prompt();
        await gate.Entered.WaitAsync(Deadline, Token);
        var second = (await Prompt()).DetachedTaskId!.Value;
        var start = await Next(Start);
        Assert.True(await _runner.CancelDetachedAsync(_root, second, Token));
        gate.Release();
        var held = await Until(s => s.Pending.Length == 2 && s.Pending.All(d => d.Kind == Result));
        Assert.Empty(held.Eligible);
        Assert.Empty(await Deliver(start));
        Assert.Single(b.Requests);
        await _runner.SetWakeAsync(_root, new(), Token);
        await wake.Entered.WaitAsync(Deadline, Token);
        await _runner.SetWakeAsync(_root, new(false), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt("lost"));
        wake.Release();
        var committed = await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
        Assert.Empty(committed.Eligible);
        Assert.Single(committed.Pending);
        await _runner.SetWakeAsync(_root, new(), Token);
        var done = await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
        Assert.Equal(held.Pending, done.Receipts.Where(r => r.Delivery.Kind == Result).Select(r => r.Delivery));
        Assert.Equal(4, a.Requests.Length);
    }

    [Fact]
    public async Task WorkerDetachedPublicationWinsLastSlotAgainstLinkedDescendant()
    {
        var gate = new ChatBarrier();
        var middleware = new AgentMiddleware(tool: [(_, next, _) =>
        {
            next(after: (_, _) => new ValueTask(gate.WaitAsync(Token)));
            return default;
        }]);
        using var a = new ScriptedChatClient(Assign(), Detach());
        using var b = new ScriptedChatClient(Assign(target: "c"), Say("independent"));
        using var c = new ScriptedChatClient();
        await using var worker = await Workers(new("a", "", a), new("b", "", b, middleware: middleware),
            limits: new(MaxDepth: 2, MaxOpenTasks: 2), nested: new("c", "", c));
        await _runner.SetWakeAsync(_root, new(false), Token);
        await Prompt();
        var linked = Step(Start);
        await gate.Entered.WaitAsync(Deadline, Token);
        try
        {
            Assert.NotNull((await Prompt()).DetachedTaskId);
        }
        finally { gate.Release(); }
        Assert.Equal(RunFailure.Limit, (await linked).Failure);
        var done = await Until(s => s.Tasks[1].Status == Completed);
        Assert.Equal(2, done.Tasks.Length);
        Assert.Empty(c.Requests);
        Assert.Equal(done.Tasks[0].Link.TaskId, Assert.Single(done.Eligible).TaskId);
    }

    [Fact]
    public async Task WorkerStoreRejectsStaleVersionOwnerAndQueueWithoutPartialWrites()
    {
        IAtomicTaskStore port = _store;
        var signals = new TaskSignals(null);
        var root = new AgentThread(Guid.NewGuid(), "lead", 0, null);
        var initial = new TaskImage();
        Assert.True(port.TryCommit(new(root.Id, null, initial, Create: root), signals));
        var before = await _store.ReadAsync(root.Id, Token);
        var run = new Run(Guid.NewGuid(), root.Id, "begin", RunStatus.Created);
        var claim = RunAdmission.Prepare(before, run, null, null);
        var running = initial with { Version = 1 };
        var start = new TaskChange(root.Id, 0, running, before, claim);
        Assert.True(port.TryCommit(start, signals));
        Assert.False(port.TryCommit(start, signals));
        var active = await _store.ReadAsync(root.Id, Token);
        var complete = new TaskChange(root.Id, 1, running with { Version = 2 }, active,
            Terminal: claim!.Run with { Status = RunStatus.Completed });
        Assert.False(port.TryCommit(complete with { Expected = active with { Thread = active.Thread with { AgentId = "other" } } }, signals));
        await _store.EnqueueAsync(root.Id, root.AgentId, QueuedInputKind.FollowUp, "late", null, new(), Token);
        var queued = await _store.ReadAsync(root.Id, Token);
        Assert.Equal(active.Thread, queued.Thread);
        Assert.False(port.TryCommit(complete, signals));
        Assert.Same(running, port.Load(root.Id));
        Assert.Same(queued, await _store.ReadAsync(root.Id, Token));
        Assert.True(port.TryCommit(complete with { Expected = queued }, signals));
        Assert.Single((await _store.ReadAsync(root.Id, Token)).PendingInputs);
    }
}
