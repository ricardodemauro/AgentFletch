using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Workers;

// Only newly created roots are enrolled in the live worker. An archived root
// must never enter its scan, even just to inspect effect holds.
internal sealed class BackgroundWork
{
    private readonly DelegationWorker _worker;
    private readonly AgentRunner _inspection;
    public AgentRunner Runner { get; }

    public BackgroundWork(SqliteAgentStore store, AgentRegistry registry)
    {
        AgentRunner Create() => AgentRunner.CreateDelegating(store, registry, [],
            [new(Plans.Organizer, Plans.Child)], new(1, 1, 1, 1));
        Runner = Create();
        _inspection = Create();
        _worker = new(Runner, maxConcurrency: 2);
    }

    public bool Running => _worker.State == WorkerState.Running && !_worker.Completion.IsCompleted;
    public ValueTask Start(CancellationToken token) => _worker.StartAsync(token);

    public async Task<bool> Held(Guid id, bool archive, CancellationToken token)
    {
        if (archive)
            await _inspection.AttachTaskRootAsync(id, token);
        var reader = archive ? _inspection : Runner;
        return !(await reader.InspectTaskEffectHoldsAsync(id, token)).IsEmpty;
    }

    public async Task Stop()
    {
        // Disposal closes admission and joins all admitted worker turns. Keep
        // the worker's failure visible without printing run IDs or exceptions.
        try { await _worker.DisposeAsync(); }
        catch (InvalidOperationException)
        {
            Environment.ExitCode = 1;
            Console.Error.WriteLine("Background worker requires reconciliation. Inspect saved workshops before restarting.");
        }
    }
}
