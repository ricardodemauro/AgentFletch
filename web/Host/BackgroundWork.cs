using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Workers;

// Only new or explicitly reopened roots are enrolled in the live worker. An archived root
// must never enter its scan, even just to inspect effect holds.
internal sealed class BackgroundWork
{
    private readonly DelegationWorker _worker;
    public AgentRunner Inspection { get; }
    public AgentRunner Runner { get; }

    public BackgroundWork(SqliteAgentStore store, AgentRegistry registry, string parent = Plans.Organizer, string child = Plans.Child)
    {
        AgentRunner Create() => AgentRunner.CreateDelegating(store, registry, [],
            [new(parent, child)], new(1, 1, 1, 1));
        Runner = Create();
        Inspection = Create();
        _worker = new(Runner, maxConcurrency: 2);
    }

    public bool Running => _worker.State == WorkerState.Running && !_worker.Completion.IsCompleted;
    public ValueTask Start(CancellationToken token) => _worker.StartAsync(token);

    public async Task Stop()
    {
        // Disposal closes admission and joins all admitted worker turns. Keep
        // the worker's failure visible without printing run IDs or exceptions.
        try { await _worker.DisposeAsync(); }
        catch (InvalidOperationException)
        {
            Environment.ExitCode = 1;
            Console.Error.WriteLine("Background worker requires reconciliation. Inspect saved background tasks before restarting.");
        }
    }
}
