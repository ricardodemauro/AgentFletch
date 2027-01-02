using AgentFletch;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using static AgentFletch.IntegrationTests.ScheduleProbes;

// Private test process only. The browser never gets a seed or dispatch endpoint.
internal static class ScheduleSeed
{
    internal static async Task Run(string directory)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        var store = await SqliteAgentStore.OpenExistingAsync(directory, token);
        var ledger = new SqliteScheduleLedger(store);
        if (await ledger.HasSchedulesAsync(token) || !File.Exists(Path.Combine(directory, "schedule-owner")))
            throw new InvalidOperationException("Fresh browser fixture required.");
        var owner = await SchedulePanel.IdentityAsync(directory, ledger);
        var address = new ScheduleAddress(owner, Guid.NewGuid());
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(now);
        var definition = new ScheduleDefinition("Synthetic timeout", "Synthetic test only", new Elapsed(now, 60), 0);
        async Task<ScheduleReceipt> Apply(ScheduleAddress target, long version, ScheduleCommand command) =>
            await ledger.ApplyAsync(target, version, Guid.NewGuid(), command, now, token);
        await Apply(new(Guid.NewGuid(), Guid.NewGuid()), 0, new Provision("Foreign", "private", definition with { Title = "Foreign fixture" }));
        await Apply(address, 0, new Provision("News", "synthetic-probe-v1", definition));
        var root = (await ledger.ReadAsync(address, token)).Root;
        await Apply(address, 1, new ConfirmRoot(root));
        await Apply(address, 2, new BeginPlanning());
        var slot = (await Apply(address, 3, new ManualWake())).Changes.Single();
        var wake = new Wake(address, root, slot.Id, 1, 4, 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Probe(_ => { entered.SetResult(); return release.Task; });
        using var model = new ScriptedChatClient(RequestProbe());
        var registry = WithProbe(model, tool);
        var grant = new WakeGrant(wake, registry.Get(root.Agent), _ => true, tool);
        var active = ledger.AdmitAsync(wake, registry, grant, clock, token);
        try
        {
            await entered.Task.WaitAsync(token);
            var run = (await store.ReadAsync(root.ThreadId, token)).Thread.ActiveRunId!.Value;
            clock.Advance(TimeSpan.FromMinutes(2));
            while ((await ledger.ReadRunAsync(address, run, clock, token)).Status != WakeStatus.TimeoutPending)
                await Task.Delay(10, token);
            Console.WriteLine("pending");
            if (await Console.In.ReadLineAsync(token) != "settle") throw new InvalidOperationException();
        }
        finally { release.TrySetResult(); }
        var result = await active;
        var proof = await ledger.ReadRunAsync(address, result.Receipt.RunId!.Value, clock, token);
        if (!proof.EffectHold || proof.Status != WakeStatus.TimedOut || tool.Calls != 1 || model.Requests.Length != 1)
            throw new InvalidOperationException();
    }
}
