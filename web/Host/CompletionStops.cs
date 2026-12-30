using AgentFletch;

// Advisory only. Never change runner settlement, grant authority or infer a stop
// from token totals. Eviction and process restart restore generic failure advice.
internal sealed class CompletionStops
{
    private readonly Queue<(Guid Run, int Call)> _recent = new();

    public void Record(Guid run, int call)
    {
        lock (_recent)
        {
            if (_recent.Count == 128) _recent.Dequeue();
            _recent.Enqueue((run, call));
        }
    }

    public bool Matches(Run? run)
    {
        if (run is not { Status: RunStatus.Failed, Failure: RunFailure.Model }) return false;
        lock (_recent) return _recent.Contains((run.Id, run.ModelCalls));
    }
}
