using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Scheduling.Timers;
using AgentFletch.Storage.Sqlite;

// Local browser acceptance only. Use the same UTC clock as the run journal.
internal sealed class ScriptSession(string directory, bool create) : IScheduleSample
{
    public Guid Id => Guid.Empty;
    public bool Scripts => true;
    public TimeProvider Clock { get; } = TimeProvider.System;
    private DateTimeOffset Now => Clock.GetUtcNow();
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid, Active> active = [];
    // Captured once under the exclusive directory lock, before starting any new work.
    private readonly Dictionary<Guid, Guid> interrupted = [];
    public Guid? Interrupted(Guid schedule) => interrupted.TryGetValue(schedule, out var run) ? run : null;
    private readonly AgentRegistry agents = new([Registration("Echo", new EchoClient()), Registration("Outline", new OutlineClient())]);
    private TimerStore? timers;
    private Projection projection = null!;
    private SqliteScheduleLedger ledger = null!;
    private SqliteAgentStore store = null!;
    private Guid owner;
    private bool closing;

    private static AgentRegistration Registration(string name, Microsoft.Extensions.AI.IChatClient client) =>
        new(new AgentDefinition(name, "", client, limits: new RunLimits(maxModelCalls: 1, maxToolCalls: 0)));

    private sealed class Active
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion = Task.CompletedTask;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Request(Guid Operation, long Version, Guid? Permit, int? Minutes, Guid? Run);

    private bool Supported(ScheduleSnapshot plan) =>
        plan.Address.Owner == owner && plan.Root.Binding == ScriptPermit.Profile && plan.Root.Agent is "Echo" or "Outline";

    public async Task MapAsync(RouteGroupBuilder group, SqliteScheduleLedger journal, SqliteAgentStore database, Guid identity)
    {
        ledger = journal;
        store = database;
        owner = identity;
        var catalog = new List<ScheduleAddress>();
        for (int offset = 0; ; offset += 100)
        {
            var page = await ledger.ListAsync(owner, offset, 100);
            foreach (var row in page)
            {
                var address = new ScheduleAddress(owner, row.Id);
                var plan = await ledger.ReadAsync(address);
                if (!Supported(plan)) throw new InvalidOperationException("Use a dedicated script directory.");
                if ((await store.ReadAsync(plan.Root.ThreadId, CancellationToken.None)).Thread.ActiveRunId is Guid run)
                    interrupted.Add(address.Schedule, run);
                catalog.Add(address);
                if (plan.State != ScheduleState.Planning) continue;
                if (!Approved(plan) || interrupted.ContainsKey(address.Schedule))
                    await ledger.ApplyAsync(address, plan.Version, Guid.NewGuid(), new PausePlanning(), Now);
                else if (plan.Manual != null || plan.Waiting is { } slot && (plan.Definition.CatchUpMinutes == 0 ||
                    Now - slot.Resolved > TimeSpan.FromMinutes(plan.Definition.CatchUpMinutes)))
                    await ledger.ApplyAsync(address, plan.Version, Guid.NewGuid(), new RetirePendingScript(), Now);
            }
            if (page.Count < 100) break;
        }
        projection = new Projection(ledger, catalog, Clock, Due);
        timers = await TimerStore.OpenAsync(directory, create, projection, Clock, CancellationToken.None);
        await gate.WaitAsync();
        try { foreach (var address in catalog) await Start(address); }
        finally { gate.Release(); }
        await timers.Scheduler.Start();
        group.MapPost("/{id:guid}/script/{action}", (Guid id, string action, Request body, HttpContext http) =>
            Change(new(owner, id), action, body, http.RequestAborted));
    }

    private bool Approved(ScheduleSnapshot plan) =>
        Supported(plan) && plan.Permit?.Matches(plan.Address, plan.Root, plan.Revision, Now) == true;

    private async Task<IResult> Change(ScheduleAddress address, string action, Request body, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var plan = await ledger.ReadAsync(address, token);
            if (closing || !Supported(plan) || body.Operation == Guid.Empty || body.Version != plan.Version ||
                body.Permit != plan.Permit?.Id || (action == "cancel") != body.Run.HasValue ||
                (action == "approve") != body.Minutes.HasValue) return Results.Conflict();
            if (interrupted.ContainsKey(address.Schedule) && action != "revoke") return Results.Conflict();
            if (action == "cancel")
            {
                if (!active.TryGetValue(address.Schedule, out var item) ||
                    (await store.ReadAsync(plan.Root.ThreadId, token)).Thread.ActiveRunId != body.Run)
                    return Results.Conflict();
                token.ThrowIfCancellationRequested();
                item.Stop.Cancel();
                return Results.Accepted();
            }
            ScheduleCommand command = action switch
            {
                "approve" => new ApproveScript(body.Minutes!.Value),
                "resume" when Approved(plan) => new BeginPlanning(),
                "pause" => new PausePlanning(),
                "revoke" when body.Permit != null => new RevokeScript(body.Permit.Value),
                "run" when Approved(plan) && !active.ContainsKey(address.Schedule) => new ManualWake(),
                _ => throw new InvalidOperationException()
            };
            if (command is ManualWake && (await store.ReadAsync(plan.Root.ThreadId, token)).Thread.ActiveRunId != null)
                return Results.Conflict();
            var receipt = await ledger.ApplyAsync(address, plan.Version, body.Operation, command, Now, token);
            if (receipt.Version != plan.Version + 1) return Results.Conflict();
            // Once committed, the browser connection no longer owns this work.
            projection.Register(address);
            await projection.ReconcileAsync(address, false, CancellationToken.None);
            await Start(address);
            return Results.NoContent();
        }
        finally { gate.Release(); }
    }

    private async Task Due(ScheduleAddress address, Quartz.TriggerKey signal, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (!closing && await projection.ReconcileAsync(address, false, token, signal)) await Start(address);
        }
        finally { gate.Release(); }
    }

    // Called only after projection releases its lock. No model work in the Quartz job.
    private async Task Start(ScheduleAddress address)
    {
        if (closing || active.ContainsKey(address.Schedule)) return;
        var plan = await ledger.ReadAsync(address);
        if (plan.State != ScheduleState.Planning) return;
        if (!Approved(plan))
        {
            await ledger.ApplyAsync(address, plan.Version, Guid.NewGuid(), new PausePlanning(), Now);
            await projection.ReconcileAsync(address, false, CancellationToken.None);
            return;
        }
        var slot = plan.Manual ?? plan.Waiting;
        if (slot == null) return;
        var snapshot = await store.ReadAsync(plan.Root.ThreadId, CancellationToken.None);
        if (snapshot.Thread.ActiveRunId != null || snapshot.Runs.Any(r => r.Status == RunStatus.Interrupted)) return;
        var wake = new Wake(address, plan.Root, slot.Id, slot.Revision, plan.Version, snapshot.Thread.Revision);
        var grant = new WakeGrant(wake, agents.Get(plan.Root.Agent), _ => true, Permit: plan.Permit);
        var item = new Active();
        active.Add(address.Schedule, item);
        item.Completion = Task.Run(() => Execute(item, wake, grant));
        // Serialize the version-changing lease commit with timer callbacks and
        // owner actions. Release the gate before waiting for model settlement.
        await item.Admitted.Task;
    }

    private async Task Execute(Active item, Wake wake, WakeGrant grant)
    {
        var settled = false;
        try
        {
            var result = await ledger.AdmitAsync(wake, agents, grant, Clock, item.Stop.Token, item.Admitted);
            settled = result.Execution != null;
        }
        catch (OperationCanceledException) when (item.Stop.IsCancellationRequested) { }
        catch (InvalidOperationException) { /* Failed closed. Never replay an uncertain claim. */ }
        finally
        {
            item.Admitted.TrySetResult();
            await gate.WaitAsync();
            try
            {
                active.Remove(wake.Address.Schedule);
                item.Stop.Dispose();
                if (settled) await Start(wake.Address);
            }
            finally { gate.Release(); }
        }
    }

    public async Task<string?> ResultAsync(RunEvidence evidence, CancellationToken token)
    {
        var snapshot = await store.ReadAsync(evidence.Thread, token);
        if (snapshot.Messages.Where(m => m.RunId == evidence.Run).ToArray() is
            [{ Role: MessageRole.Assistant, Content: [TextBlock { Text.Length: <= 4200 } text] }])
            return text.Text;
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        closing = true;
        var work = active.Values.ToArray();
        foreach (var item in work) item.Stop.Cancel();
        gate.Release();
        try
        {
            await Task.WhenAll(work.Select(x => x.Completion));
        }
        finally
        {
            if (timers != null) await timers.DisposeAsync();
            gate.Dispose();
        }
    }
}
