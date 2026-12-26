using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private sealed class TwoEffects : ITool<string, string>
    {
        public ChatBarrier[] Gates { get; } = [new(), new()];
        public int Count;
        public string Name => "probe";
        public string Description => "Fixture";
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            await Gates[Interlocked.Increment(ref Count) - 1].WaitAsync(CancellationToken.None);
            throw new IOException("Unconfirmed");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TwoHoldsBlockReadinessUntilExplicitClearance(bool sqlite, bool detached)
    {
        var folder = Directory.CreateTempSubdirectory();
        var effects = new TwoEffects();
        using var a = new ScriptedChatClient(detached ? Detach() : Assign(), detached ? Detach() : Assign(), Say("received"), Say("received"));
        using var b = new ScriptedChatClient(Effect(), Effect());
        try
        {
            if (sqlite)
                await DurableRoot(folder.FullName, a, b, effects);
            else
            {
                _parent = new("a", "", a);
                var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b, [effects]))]);
                _runner = AgentRunner.CreateDelegating(_store, registry, [new("a", "b")], [new("a", "b")]);
                _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            }
            var worker = new DelegationWorker(_runner, 2);
            await worker.StartAsync(Token);
            List<Task> streams = [];
            for (int i = 0; i < 2; i++)
            {
                await Prompt();
                if (!detached)
                    streams.Add(Deliver(await Next(Start)));
                await effects.Gates[i].Entered.WaitAsync(Deadline, Token);
            }
            if (detached)
                Assert.True(await _runner.AbortLinkedAsync(_root, Token));
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var host = _runner.WaitForHostWorkAsync(_root, wait.Token).AsTask();
            foreach (var gate in effects.Gates)
                gate.Release();
            if (detached)
            {
                Assert.Equal(2, (await worker.Completion.WaitAsync(Deadline, Token)).UnresolvedRunIds.Length);
                await Assert.ThrowsAsync<InvalidOperationException>(() => worker.DisposeAsync().AsTask());
                Assert.Throws<InvalidOperationException>(() => new DelegationWorker(_runner));
                await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ReconcileTaskDispatchAsync(Token).AsTask());
            }
            else
            {
                await Task.WhenAll(streams);
                Assert.Equal(WorkerState.Running, worker.State);
            }
            var holds = await _runner.InspectTaskEffectHoldsAsync(_root, Token);
            Assert.Equal(2, holds.Length);
            Assert.False(host.IsCompleted);
            var state = await State();
            Assert.Equal(2, state.Pending.Length);
            Assert.Empty(state.Eligible);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Read(_runner.DrainAsync(_parent, _root, Token)));
            var operation = Guid.NewGuid();
            Assert.True(await _runner.ClearTaskEffectHoldAsync(holds[0], operation, Token));
            Assert.Empty((await State()).Eligible);
            Assert.False(host.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearTaskEffectHoldAsync(holds[1], Guid.NewGuid(), Token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ClearTaskEffectHoldAsync(holds[1], operation, Token).AsTask());
            var last = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
            Assert.True(await _runner.ClearTaskEffectHoldAsync(last, Guid.NewGuid(), Token));
            Assert.True(await _runner.ClearTaskEffectHoldAsync(holds[0], operation, Token));
            Assert.False(await _runner.ClearTaskEffectHoldAsync(holds[0], Guid.NewGuid(), Token));
            if (detached)
            {
                await _runner.ReconcileTaskDispatchAsync(Token);
                Assert.True((await State()).Paused);
                Assert.Empty((await State()).Eligible);
                await Read(_runner.DrainAsync(_parent, _root, Token));
                worker = new DelegationWorker(_runner);
                await worker.StartAsync(Token);
                await Until(s => s.Receipts.Count(r => r.Delivery.Kind == Result && r.Status == RunStatus.Completed) == 2);
            }
            else
            {
                Assert.Equal(state.Pending[0].DeliveryId, (await host.WaitAsync(Deadline, Token)).DeliveryId);
                await Step(Result);
                await Step(Result);
            }
            await worker.DisposeAsync();
            if (detached) { await wait.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host); }
            Assert.Empty((await State()).Pending);
            Assert.Equal(2, effects.Count);
        }
        finally
        {
            foreach (var gate in effects.Gates)
                gate.Release();
            folder.Delete(true);
        }
    }
}
