using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AgentFletch;

// Retrospective signals only. No Activity is current during execution or provider I/O.
internal static class RunDiagnostics
{
    private const string Name = "AgentFletch", Version = "1.0";
    private static readonly ActivitySource Source = new(Name, Version);
    private static readonly Meter Meter = new(Name, Version);
    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("agentfletch.runs", "{run}");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("agentfletch.run.duration", "s");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("agentfletch.model.attempts", "{attempt}");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("agentfletch.model.duration", "s");
    private static readonly Counter<long> Tokens = Meter.CreateCounter<long>("agentfletch.model.tokens", "{token}");
    private static readonly Counter<long> Estimates = Meter.CreateCounter<long>("agentfletch.model.estimated_input", "{token}");
    private static readonly Counter<long> Proposals = Meter.CreateCounter<long>("agentfletch.tool.proposals", "{proposal}");
    private static readonly Counter<long> Dispatches = Meter.CreateCounter<long>("agentfletch.tool.dispatches", "{dispatch}");
    private static readonly Counter<long> Receipts = Meter.CreateCounter<long>("agentfletch.tool.receipts", "{receipt}");
    private static readonly Counter<long> Deliveries = Meter.CreateCounter<long>("agentfletch.task.deliveries", "{delivery}");
    private static readonly Counter<long> Occurrences = Meter.CreateCounter<long>("agentfletch.schedule.occurrences", "{occurrence}");

    internal static void Emit(RunMeasurement run, DateTimeOffset utc, Guid? continuation, (Guid Schedule, Guid Occurrence)? wake)
    {
        var ambient = Activity.Current;
        try
        {
            Activity.Current = null;
            var outcome = run.Failure == RunFailure.Timeout ? "Timeout" : run.Status.ToString();
            try
            {
                KeyValuePair<string, object?> status = new("outcome", outcome);
                Runs.Add(1, status);
                Duration.Record(run.Elapsed.TotalSeconds, status);
                if (run.DeliveryId.HasValue) Deliveries.Add(1, status);
                if (wake.HasValue) Occurrences.Add(1, status);
                foreach (var attempt in run.Attempts)
                {
                    KeyValuePair<string, object?> result = new("outcome", attempt.Outcome.ToString());
                    Attempts.Add(1, result);
                    Latency.Record(attempt.Elapsed.TotalSeconds, result);
                    if (attempt.EstimatedInputTokens is >= 0 and long estimate) Estimates.Add(estimate);
                    if (attempt.ReportedUsage?.InputTokens is >= 0 and long input) Tokens.Add(input, new KeyValuePair<string, object?>("direction", "input"));
                    if (attempt.ReportedUsage?.OutputTokens is >= 0 and long output) Tokens.Add(output, new KeyValuePair<string, object?>("direction", "output"));
                }
                if (run.ToolCalls > 0) Proposals.Add(run.ToolCalls);
                foreach (var receipt in run.Receipts)
                {
                    if (receipt.Dispatched) Dispatches.Add(1);
                    Receipts.Add(1, new KeyValuePair<string, object?>("outcome", receipt.Status.ToString()));
                }
            }
            catch (Exception) { /* A local metrics listener can throw. */ }

            using var root = Source.StartActivity("agentfletch.run", ActivityKind.Internal, default(ActivityContext), startTime: utc);
            if (root == null) return;
            root.SetEndTime((utc + run.Elapsed).UtcDateTime);
            root.SetTag("run.id", run.RunId.ToString()).SetTag("thread.id", run.ThreadId.ToString())
                .SetTag("agent.hash", run.AgentHash).SetTag("outcome", outcome);
            if (run.Failure != null) root.SetTag("failure", run.Failure.ToString());
            if (run.Status is RunStatus.Failed or RunStatus.Interrupted) root.SetStatus(ActivityStatusCode.Error);
            if (run.TaskId is Guid task) root.SetTag("task.id", task.ToString());
            if (run.DeliveryId is Guid delivery) root.SetTag("delivery.id", delivery.ToString());
            if (continuation is Guid prior) root.SetTag("continuation.id", prior.ToString());
            if (wake is { } slot)
                root.SetTag("schedule.id", slot.Schedule.ToString()).SetTag("occurrence.id", slot.Occurrence.ToString());

            foreach (var attempt in run.Attempts)
            {
                using var span = Source.StartActivity("agentfletch.model", ActivityKind.Internal, root.Context,
                    startTime: utc + attempt.Offset);
                span?.SetEndTime((utc + attempt.Offset + attempt.Elapsed).UtcDateTime)
                    .SetTag("attempt", attempt.Number).SetTag("outcome", attempt.Outcome.ToString());
                if (attempt.Outcome is MiddlewareOutcome.Failed or MiddlewareOutcome.Rejected)
                    span?.SetStatus(ActivityStatusCode.Error);
            }
            foreach (var receipt in run.Receipts)
            {
                using var span = Source.StartActivity("agentfletch.tool", ActivityKind.Internal, root.Context,
                    startTime: utc + receipt.Offset);
                span?.SetEndTime((utc + receipt.Offset + receipt.Elapsed).UtcDateTime)
                    .SetTag("call.hash", receipt.CallHash).SetTag("tool.hash", receipt.ToolHash)
                    .SetTag("dispatched", receipt.Dispatched).SetTag("outcome", receipt.Status.ToString());
                if (receipt.Reason != null) span?.SetTag("reason", receipt.Reason);
                if (receipt.Status is InvocationStatus.Uncertain or InvocationStatus.Rejected)
                    span?.SetStatus(ActivityStatusCode.Error);
            }
        }
        finally { Activity.Current = ambient; }
    }
}
