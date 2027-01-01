using System.Collections.Concurrent;
using System.Diagnostics;

namespace AgentFletch.IntegrationTests;

internal sealed class SettlementSpans : IDisposable
{
    private readonly ConcurrentQueue<Activity> roots = new();
    private readonly ActivityListener listener;

    internal SettlementSpans()
    {
        listener = new()
        {
            ShouldListenTo = source => source.Name == "AgentFletch",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span => { if (span.OperationName == "agentfletch.run") roots.Enqueue(span); }
        };
        ActivitySource.AddActivityListener(listener);
    }

    internal Activity Single(Guid id) => Assert.Single(roots, span => id.ToString() == span.GetTagItem("run.id") as string);
    public void Dispose() => listener.Dispose();
}
