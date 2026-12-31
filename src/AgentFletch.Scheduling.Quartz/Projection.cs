using Quartz;

namespace AgentFletch.Scheduling.Timers;

internal sealed class Pulse(Projection projection) : IJob
{
    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) =>
        new(projection.SignalAsync(context.JobDetail.Key, context.Trigger.Key, cancellationToken));
}

internal sealed class Projection(IScheduleLedger ledger, IEnumerable<ScheduleAddress> catalog, TimeProvider clock,
    Func<ScheduleAddress, TriggerKey, CancellationToken, Task>? signalHandler = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ScheduleAddress> _owners =
        new(catalog.ToDictionary(a => a.Schedule));

    // Append-only. A schedule can never move between owners.
    internal void Register(ScheduleAddress address)
    {
        if (_owners.GetOrAdd(address.Schedule, address) != address) throw new InvalidOperationException();
    }
    private readonly SemaphoreSlim _gate = new(1);
    private IScheduler _scheduler = null!;

    // Round only the projection upward. The ledger retains the exact logical slot.
    private static DateTimeOffset FireAt(ScheduleSlot slot)
    {
        var remainder = slot.Resolved.UtcTicks % TimeSpan.TicksPerMillisecond;
        return remainder == 0 ? slot.Resolved : slot.Resolved.AddTicks(TimeSpan.TicksPerMillisecond - remainder);
    }

    internal async Task InitializeAsync(IScheduler scheduler, CancellationToken token)
    {
        if (_scheduler != null) throw new InvalidOperationException("Projection already bound.");
        _scheduler = scheduler;
        foreach (var address in _owners.Values)
            await ReconcileAsync(address, true, token);
    }

    private static JobKey Job(Guid id) => new(id.ToString("N"));
    internal static TriggerKey Key(ScheduleSnapshot plan) =>
        new(FormattableString.Invariant($"{plan.Next!.Id:N}-{plan.Revision}-{plan.Generation}"));

    internal async Task SignalAsync(JobKey job, TriggerKey trigger, CancellationToken token)
    {
        if (!Guid.TryParseExact(job.Name, "N", out var id) || !_owners.TryGetValue(id, out var address) || job != Job(id))
            return;
        if (signalHandler == null) await ReconcileAsync(address, false, token, trigger);
        else await signalHandler(address, trigger, token);
    }

    internal async Task<bool> ReconcileAsync(ScheduleAddress address, bool recovering, CancellationToken token, TriggerKey? signal = null)
    {
        if (_owners[address.Schedule] != address) throw new KeyNotFoundException();
        await _gate.WaitAsync(token);
        try
        {
            var plan = await ledger.ReadAsync(address, token);
            var now = clock.GetUtcNow();
            if (signal != null && (plan.Next == null || signal != Key(plan))) return false;
            // A consumed one-shot still needs projecting if UTC moved backwards.
            var early = signal != null && now < plan.Next!.Resolved;
            if (plan.Next is { } slot && slot.Resolved <= now)
            {
                await ledger.ApplyAsync(address, plan.Version, Guid.NewGuid(),
                    new AdvancePlan(plan.Generation, slot.Id, recovering), now, token);
                plan = await ledger.ReadAsync(address, token);
            }
            var job = Job(address.Schedule);
            if (!await MatchesAsync(plan, job, token))
            {
                await _scheduler.DeleteJob(job, token);
                if (plan.Next != null)
                {
                    var detail = JobBuilder.Create<Pulse>().WithIdentity(job).Build();
                    var trigger = TriggerBuilder.Create().WithIdentity(Key(plan)).ForJob(job).StartAt(FireAt(plan.Next)).Build();
                    await _scheduler.ScheduleJob(detail, trigger, cancellationToken: token);
                }
            }
            if (!await MatchesAsync(plan, job, token) ||
                (await ledger.ReadAsync(address, token)).Generation != plan.Generation)
                throw new InvalidOperationException("Projection not confirmed. Reconcile again.");
            return !early && plan.Waiting != null;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> MatchesAsync(ScheduleSnapshot plan, JobKey job, CancellationToken token)
    {
        var timers = await _scheduler.GetTriggersOfJob(job, token);
        if (plan.Next == null) return timers.Count == 0;
        return timers.Count == 1 && timers.Single() is ISimpleTrigger { RepeatCount: 0 } timer &&
            timer.Key == Key(plan) && timer.StartTimeUtc == FireAt(plan.Next) &&
            timer.NextFireTimeUtc == FireAt(plan.Next) &&
            await _scheduler.GetTriggerState(timer.Key, token) == TriggerState.Normal;
    }
}
