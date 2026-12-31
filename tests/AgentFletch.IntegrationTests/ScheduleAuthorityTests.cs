using System.Data.Common;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private sealed class Probe(Func<CancellationToken, Task> action) : ITool<string, string>
    {
        public string Name => "probe";
        public string Description => "Synthetic only";
        public int Calls { get; private set; }
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls++;
            await action(cancellationToken);
            return input;
        }
    }

    private static AgentRegistry WithProbe(ScriptedChatClient model, Probe probe, Func<bool>? permit = null) =>
        new([new AgentRegistration(new AgentDefinition("News", "Synthetic only", model, tools: [probe],
            limits: new RunLimits(maxModelCalls: 2, maxToolCalls: 1), allowTool: (_, call) => call.Name == probe.Name && permit?.Invoke() != false))]);

    private static ChatScript RequestProbe(ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent("a", "probe", new Dictionary<string, object?> { ["input"] = "sample" })])
        { FinishReason = ChatFinishReason.ToolCalls }], barrier);

    [Fact]
    public async Task ApprovalBindsExactOwnerProfileRegistrationAndToolAndStopsAtRevokedContinuation()
    {
        var store = await Open();
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        var clock = new Clock(plan.Next!.Resolved);
        using var model = new ScriptedChatClient(RequestProbe(), Reply("new day"));
        bool current = true;
        var probe = new Probe(_ => { current = false; return Task.CompletedTask; });
        var registry = WithProbe(model, probe);
        var grant = new WakeGrant(wake, registry.Get("News"), _ => current, probe);
        foreach (var denied in new[] {
            grant with { Wake = wake with { Address = wake.Address with { Owner = Guid.NewGuid() } } },
            grant with { Wake = wake with { Root = wake.Root with { Binding = "profile-v2" } } },
            grant with { Registration = WithProbe(model, probe).Get("News") },
            grant with { Tool = new Probe(_ => Task.CompletedTask) },
            grant with { Current = _ => throw new IOException() } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.AdmitAsync(wake, registry, denied, clock, Token));
        Assert.Empty((await store.ReadAsync(wake.Root.ThreadId, Token)).Runs);

        var stopped = await ledger.AdmitAsync(wake, registry, grant, clock, Token);
        Assert.Equal(RunFailure.Rejected, stopped.Execution!.Run.Failure);
        Assert.Single(model.Requests);
        var snapshot = await store.ReadAsync(wake.Root.ThreadId, Token);
        Assert.Equal(InvocationStatus.Succeeded, Assert.Single(snapshot.Invocations).Status);
        var later = await ledger.ReadAsync(_address, Token);
        var next = await Due(ledger, later, snapshot.Thread.Revision);
        current = true;
        var result = await ledger.AdmitAsync(next, registry, grant with { Wake = next }, new Clock(later.Next!.Resolved), Token);
        Assert.Equal(RunStatus.Completed, result.Execution!.Run.Status);
        Assert.Equal(1, probe.Calls);
    }

    private sealed class RevokeAtCheckpoint : DbTransactionInterceptor
    {
        public bool Current { get; private set; } = true;
        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (eventData.Context is ConversationDb db && db.ToolInvocations.Local.Any(i => i.Status == InvocationStatus.Executing))
                Current = false;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RevocationWhileModelOrExecutionCheckpointIsInFlightPreventsInvocation(bool atCheckpoint, bool nativeOnly)
    {
        var gate = new ChatBarrier();
        var policy = new RevokeAtCheckpoint();
        var store = new SqliteAgentStore(await Open(), policy);
        var ledger = new SqliteScheduleLedger(store);
        var plan = await Plan(ledger, Daily);
        var wake = await Due(ledger, plan, 0);
        using var model = new ScriptedChatClient(RequestProbe(gate));
        var probe = new Probe(_ => Task.CompletedTask);
        var registry = WithProbe(model, probe, () => !nativeOnly || policy.Current);
        bool current = true;
        var grant = new WakeGrant(wake, registry.Get("News"), _ => current && (nativeOnly || policy.Current), probe);
        var pending = ledger.AdmitAsync(wake, registry, grant, new Clock(plan.Next!.Resolved), Token);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(15), Token);
            current = atCheckpoint;
        }
        finally { gate.Release(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(15), Token);
        var snapshot = await store.ReadAsync(wake.Root.ThreadId, Token);
        Assert.Equal(atCheckpoint ? InvocationStatus.Uncertain : InvocationStatus.Rejected,
            Assert.Single(snapshot.Invocations).Status);
        Assert.Equal(0, probe.Calls);
        Assert.Single(model.Requests);
    }
}
