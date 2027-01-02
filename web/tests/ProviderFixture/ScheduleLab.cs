using static AgentFletch.IntegrationTests.ScheduleProbes;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

// One synthetic schedule in a disposable test directory. No ticking timer or outbound transport.
internal sealed class ScheduleLab(bool autumn) : IScheduleSample
{
    private const string Briefing = "Sample briefing · Library opens at 9 am.";
    private readonly SemaphoreSlim gate = new(1);
    private (Guid Run, CancellationTokenSource Stop, Task<Admission> Work)? held;
    private SqliteAgentStore store = null!;
    private ScheduleRoot root = null!;
    public Guid Id { get; } = Guid.Parse("b9a4a195-e892-4dd6-8f16-72721da65934");
    public TimeProvider Clock { get; } = new ManualClock(DateTimeOffset.UtcNow);
    public TimeProvider PreviewClock { get; } = new ManualClock(new DateTimeOffset(2027, autumn ? 11 : 3, autumn ? 7 : 14, 5, 0, 0, TimeSpan.Zero));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Command(Guid Operation, long Version, Guid? Run);

    public async Task MapAsync(RouteGroupBuilder group, SqliteScheduleLedger ledger, SqliteAgentStore database, Guid owner)
    {
        store = database;
        var address = new ScheduleAddress(owner, Id);
        var now = Clock.GetUtcNow();
        var definition = new ScheduleDefinition("Synthetic briefing", "Summarize sample library hours.", new Elapsed(DateTimeOffset.UnixEpoch, 60), 0);
        if (!await ledger.HasSchedulesAsync())
        {
            await ledger.ApplyAsync(address, 0, Guid.NewGuid(), new Provision("News", "lab-v1", definition), now);
            await ledger.ApplyAsync(address, 1, Guid.NewGuid(), new ConfirmRoot((await ledger.ReadAsync(address)).Root), now);
        }
        var seed = await ledger.ReadAsync(address);
        root = seed.Root;
        if (root.Agent != "News" || root.Binding != "lab-v1" || seed.Revision != 1 || seed.Definition != definition)
            throw new InvalidOperationException();

        group.MapPost("/{id:guid}/sample/{action}", async (Guid id, string action, Command request, HttpContext http) =>
        {
            if (id != Id) return Results.NotFound();
            var token = http.RequestAborted;
            await gate.WaitAsync(token);
            try
            {
                var state = await ledger.ReadAsync(address, token);
                if (request.Version != state.Version || state.Revision != 1 || state.Root != root ||
                    request.Operation == Guid.Empty || (action == "cancel") != request.Run.HasValue) return Results.Conflict();
                if (action == "cancel")
                {
                    if (held is not { } pending || pending.Run != request.Run) return Results.Conflict();
                    token.ThrowIfCancellationRequested();
                    await StopAsync();
                    return Results.NoContent();
                }

                ScheduleCommand command = action switch
                {
                    "resume" => new BeginPlanning(),
                    "pause" => new PausePlanning(),
                    "run" or "hold" => new ManualWake(),
                    _ => throw new ArgumentException()
                };
                if (command is not ManualWake)
                {
                    await ledger.ApplyAsync(address, state.Version, request.Operation, command, now, token);
                    return Results.NoContent();
                }
                if (held != null || state.State != ScheduleState.Planning) return Results.Conflict();
                var snapshot = await store.ReadAsync(root.ThreadId, token);
                if (snapshot.Thread.ActiveRunId != null) return Results.Conflict();
                var manual = await ledger.ApplyAsync(address, state.Version, request.Operation, command, now, token);
                if (manual.Version != state.Version + 1) return Results.Conflict();
                var wake = new Wake(address, root, manual.Changes.Single().Id, 1, manual.Version, snapshot.Thread.Revision);
                var barrier = action == "hold" ? new ChatBarrier() : null;
                var stop = new CancellationTokenSource();
                var work = Execute(ledger, wake, barrier, token, stop.Token);
                try
                {
                    if (barrier != null && await Task.WhenAny(work, barrier.Entered) == barrier.Entered)
                    {
                        var run = (await store.ReadAsync(root.ThreadId, stop.Token)).Thread.ActiveRunId!.Value;
                        held = (run, stop, work);
                    }
                    else await work;
                }
                finally
                {
                    if (held == null)
                    {
                        stop.Cancel();
                        try { await work; }
                        finally { stop.Dispose(); }
                    }
                }
                return Results.NoContent();
            }
            finally { gate.Release(); }
        });
    }

    private async Task<Admission> Execute(SqliteScheduleLedger ledger, Wake wake, ChatBarrier? barrier,
        CancellationToken caller, CancellationToken stop)
    {
        using var model = new ScriptedChatClient(new ChatScript(
            [new ChatResponseUpdate(ChatRole.Assistant, Briefing) { FinishReason = ChatFinishReason.Stop }], barrier));
        var agent = new AgentRegistration(new AgentDefinition(root.Agent, "Synthetic only", model,
            limits: new RunLimits(maxToolCalls: 0, maxModelCalls: 1)));
        var grant = new WakeGrant(wake, agent, _ => !caller.IsCancellationRequested);
        return await ledger.AdmitAsync(wake, new AgentRegistry([agent]), grant, Clock, stop);
    }

    public async Task<string?> ResultAsync(RunEvidence evidence, CancellationToken token)
    {
        if (evidence.Thread == root.ThreadId && evidence.Revision == 1 &&
            (await store.ReadAsync(root.ThreadId, token)).Messages.Where(m => m.RunId == evidence.Run).ToArray()
                is [{ Role: MessageRole.Assistant, Content: [TextBlock { Text: Briefing }] }]) return Briefing;
        return null;
    }

    private async Task StopAsync()
    {
        if (held is not { } pending) return;
        pending.Stop.Cancel();
        try { await pending.Work; }
        finally { held = null; pending.Stop.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { await StopAsync(); }
        finally { gate.Dispose(); }
    }
}
