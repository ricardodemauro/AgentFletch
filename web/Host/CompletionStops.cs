using AgentFletch;

internal enum CompletionStop { Length, EmptyCall, MultipleCalls, DuplicateIdentity, WrongIndex, MalformedCall }

// Advisory only. Never change runner settlement, grant authority or infer a stop
// from token totals. Eviction and process restart restore generic failure advice.
internal sealed class CompletionStops
{
    private readonly Queue<(Guid Run, int Call, CompletionStop Reason)> _recent = new();

    public void Record(Guid run, int call, CompletionStop reason)
    {
        lock (_recent)
        {
            if (_recent.Count == 128) _recent.Dequeue();
            _recent.Enqueue((run, call, reason));
        }
    }

    private CompletionStop? Find(Run? run)
    {
        if (run is not { Status: RunStatus.Failed, Failure: RunFailure.Model }) return null;
        lock (_recent)
            foreach (var item in _recent)
                if (item.Run == run.Id && item.Call == run.ModelCalls) return item.Reason;
        return null;
    }

    public bool Matches(Run? run) => Find(run) == CompletionStop.Length;

    public string? ToolAdvice(Run? run)
    {
        var reason = Find(run) switch
        {
            CompletionStop.EmptyCall => "The model returned an empty tool request.",
            CompletionStop.MultipleCalls => "The model requested multiple tools at once.",
            CompletionStop.DuplicateIdentity => "The model repeated a tool call identity.",
            CompletionStop.WrongIndex => "The tool call index was inconsistent.",
            CompletionStop.MalformedCall => "The model returned a malformed tool request.",
            _ => null
        };
        return reason == null ? null : reason + " No tool ran from this response. Check saved steps before requesting one action at a time.";
    }
}
