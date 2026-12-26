using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using static AgentFletch.DeliveryKind;
using static AgentFletch.DelegationStatus;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private async Task<(DelegationWorker Worker, FaultingStore Fault)> FaultFixture(
        AgentDefinition lead, AgentDefinition child, bool after, Func<TaskChange, bool> fail)
    {
        var port = System.Reflection.DispatchProxy.Create<IAtomicTaskStore, FaultingStore>();
        var fault = (FaultingStore)port;
        fault.Store = _store;
        fault.After = after;
        fault.FailWrite = fail;
        _parent = lead;
        var registry = new AgentRegistry([new(lead, ["b"]), new(child)]);
        _runner = AgentRunner.CreateDelegating(port, registry, [new("a", "b")], [new("a", "b")]);
        _root = (await _runner.CreateThreadAsync("a", Token)).Id;
        var worker = new DelegationWorker(_runner, 2);
        await worker.StartAsync(Token);
        return (worker, fault);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerUnknownClaimFencesRootAndRetainsProposedId(bool after)
    {
        using var a = new ScriptedChatClient(Detach(), Say("elsewhere"));
        using var b = new ScriptedChatClient(Say("never"));
        var (worker, fault) = await FaultFixture(new("a", "", a), new("b", "", b), after,
            c => c.Claim?.Run.DeliveryId != null);
        fault.FailLoad = true;
        var waiting = _runner.WaitForHostWorkAsync(_root, Token).AsTask();
        var task = (await Prompt()).DetachedTaskId!.Value;
        var error = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
        Assert.Equal(fault.FailedWrite!.Claim!.Run.Id, Assert.Single(error.Report.UnresolvedRunIds));
        var stored = await _store.ReadTasksAsync(_root, Token);
        Assert.Equal(after ? Running : Ready, stored.Tree.Tasks[0].Status);
        Assert.Equal(after ? 1 : 0, stored.Tree.Receipts.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(Deadline, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => State().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.CancelDetachedAsync(_root, task, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt());
        var other = await _runner.CreateThreadAsync("a", Token);
        Assert.Equal(RunStatus.Completed, (await _runner.RunAsync(_parent, other.Id, "ok", Token)).Run.Status);
        Assert.Empty(b.Requests);
        await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask());
        Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
    }

    private sealed class CancellationProbe : ITool<string, string>
    {
        public string Name => "probe";
        public string Description => "Observe cancellation";
        public readonly ChatBarrier Gate = new();
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            await Gate.WaitAsync(CancellationToken.None);
            return "done";
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorkerCancellationSignalsOnlyCommittedStops(bool root, bool after)
    {
        var probe = new CancellationProbe();
        var sibling = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), root ? Effect() : Detach());
        using var b = new ScriptedChatClient(Say("independent", sibling), Effect());
        var (worker, _) = await FaultFixture(new("a", "", a, [probe]), new("b", "", b, [probe]), after,
            c => c.Terminal == null && (root ? c.Next.Paused : c.Next.Nodes.Values.Any(n => n.Task.Status == Cancelling)));
        await _runner.SetWakeAsync(_root, new(false), Token);
        var keep = (await Prompt()).DetachedTaskId!.Value;
        await sibling.Entered.WaitAsync(Deadline, Token);
        var work = Prompt();
        Guid? id = root ? null : (await work).DetachedTaskId;
        await probe.Gate.Entered.WaitAsync(Deadline, Token);
        Task<bool> Cancel() => root ? _runner.AbortLinkedAsync(_root, Token).AsTask()
            : _runner.CancelDetachedAsync(_root, id!.Value, Token).AsTask();
        try
        {
            await Assert.ThrowsAsync<IOException>(Cancel);
            Assert.Equal(after, probe.Cancelled.Task.IsCompleted);
            Assert.Equal(!after, await Cancel());
            await probe.Cancelled.Task.WaitAsync(Deadline, Token);
            Assert.False(await Cancel());
            Assert.Equal(Running, (await _runner.GetDetachedAsync(_root, keep, Token)).Status);
        }
        finally
        {
            probe.Gate.Release();
            sibling.Release();
        }
        await work.WaitAsync(Deadline, Token);
        var report = await worker.StopAsync(Token).AsTask().WaitAsync(Deadline, Token);
        Assert.Equal(Completed, (await _runner.GetDetachedAsync(_root, keep, Token)).Status);
        if (root)
        {
            Assert.Equal(RunStatus.Cancelled, (await work).Run.Status);
            Assert.True((await State()).Paused);
            await worker.DisposeAsync();
        }
        else
        {
            Assert.Equal(Interrupted, (await _runner.GetDetachedAsync(_root, id!.Value, Token)).Status);
            Assert.Single(report.UnresolvedRunIds);
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerTerminalAcknowledgementUsesCommittedCheckpoints(bool after)
    {
        var probe = new Probe();
        using var a = new ScriptedChatClient(Detach(), Say("received"));
        using var b = new ScriptedChatClient(Effect(), Say("clean"));
        var (worker, fault) = await FaultFixture(new("a", "", a), new("b", "", b, [probe]), after,
            c => c.Terminal?.DeliveryId != null);
        await Prompt();
        var error = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
        var run = fault.FailedWrite!.Terminal!;
        var child = await _store.ReadAsync(run.ThreadId, Token);
        Assert.Equal(InvocationStatus.Succeeded, Assert.Single(child.Invocations).Status);
        var state = await State();
        Assert.Equal(after ? RunStatus.Completed : RunStatus.Running, Assert.Single(state.Receipts).Status);
        await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask());
        if (after)
        {
            Assert.Empty(error.Report.UnresolvedRunIds);
            Assert.Null(child.Thread.ActiveRunId);
            Assert.Equal("clean", Assert.Single(state.Pending).Outcome!.Text);
            await using var replacement = new DelegationWorker(_runner);
            await replacement.StartAsync(Token);
            var done = await Until(s => s.Receipts.Any(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed));
            Assert.Single(done.Receipts, r => r.Delivery.Kind == Result);
            Assert.Empty(done.Pending);
        }
        else
        {
            Assert.Equal(run.Id, Assert.Single(error.Report.UnresolvedRunIds));
            Assert.Equal(run.Id, child.Thread.ActiveRunId);
            Assert.Empty(state.Pending);
            Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
        }
        Assert.Equal(1, probe.Count);
        Assert.Equal(2, b.Requests.Length);
    }

    [Fact]
    public async Task WorkerQuarantinePrecedesLostCleanTerminalAcknowledgement()
    {
        var tool = new ChatBarrier();
        var clean = new ChatBarrier();
        var probe = new Probe(tool);
        using var a = new ScriptedChatClient(Detach(), Detach());
        using var b = new ScriptedChatClient(Effect(), Say("clean", clean));
        var (worker, _) = await FaultFixture(new("a", "", a), new("b", "", b, [probe]), true,
            c => c.Terminal is { DeliveryId: not null, Status: RunStatus.Completed });
        var first = (await Prompt()).DetachedTaskId!.Value;
        await tool.Entered.WaitAsync(Deadline, Token);
        try
        {
            await Prompt();
            await clean.Entered.WaitAsync(Deadline, Token);
            await _runner.CancelDetachedAsync(_root, first, Token);
            tool.Release();
            await Until(s => s.Tasks[0].Status == Interrupted);
            Assert.Equal(WorkerState.Stopping, worker.State);
            Assert.False(worker.Completion.IsCompleted);
        }
        finally
        {
            tool.Release();
            clean.Release();
        }
        var error = await Assert.ThrowsAsync<WorkerFaultException>(() => worker.Completion.WaitAsync(Deadline, Token));
        var state = await State();
        var uncertain = Assert.Single(state.Receipts, r => r.Delivery.TaskId == first);
        Assert.Equal(uncertain.RunId, Assert.Single(error.Report.UnresolvedRunIds));
        Assert.Equal(Completed, state.Tasks[1].Status);
        Assert.Equal(2, state.Pending.Count(d => d.Kind == Result));
        Assert.Equal(1, probe.Count);
        await Assert.ThrowsAsync<WorkerFaultException>(() => worker.DisposeAsync().AsTask());
        Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
    }

    [Fact]
    public async Task WorkerHostRegistrationRetainsPublicationBeforeAwait()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Detach(), Assign() with { Barrier = gate }, Say("done"));
        using var b = new ScriptedChatClient(Say("detached"), Say("linked"));
        var (worker, proxy) = await FaultFixture(new("a", "", a), new("b", "", b), false, _ => false);
        await using var lifetime = worker;
        await Prompt();
        await gate.Entered.WaitAsync(Deadline, Token);
        // Capture the real root wait under the admission gate, then deliberately
        // defer attaching the continuation until the new Start has committed.
        var signals = proxy.Signals!;
        Task registered;
        lock (signals.Gate)
            registered = signals.Host.Wait;
        Assert.False(registered.IsCompleted);
        gate.Release();
        var ready = await Until(s => s.Eligible.Any(d => d.Kind == Start));
        await registered.WaitAsync(Deadline, Token);
        var work = await _runner.WaitForHostWorkAsync(_root, Token).AsTask().WaitAsync(Deadline, Token);
        Assert.Equal(Assert.Single(ready.Eligible).DeliveryId, work.DeliveryId);
        await Step(Start);
        await Step(Result);
        Assert.Empty((await State()).Pending);
    }
}
