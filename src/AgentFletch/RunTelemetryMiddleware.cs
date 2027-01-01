using System.Collections.Immutable;
using System.Diagnostics;

namespace AgentFletch;

public sealed record ModelMeasurement(int Number, TimeSpan Elapsed, long? EstimatedInputTokens,
    TokenUsage? ReportedUsage, MiddlewareOutcome Outcome);

public sealed record RunMeasurement(Guid ThreadId, Guid RunId, RunStatus Status, RunFailure? Failure,
    TimeSpan Elapsed, int ModelCalls, int ToolCalls, ImmutableArray<ModelMeasurement> Attempts);

/// <summary>Best-effort, metadata-only observation after confirmed settlement.
/// The host supplies a fast, nonblocking sink. Missing measurements are not proof
/// of nonexecution. Use the store for authoritative receipts.</summary>
public sealed class RunTelemetryMiddleware(Action<RunMeasurement> observe)
{
    private readonly Action<RunMeasurement> _observe = observe ?? throw new ArgumentNullException(nameof(observe));

    internal sealed class Trace(RunTelemetryMiddleware policy)
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly List<ModelMeasurement> _attempts = [];
        private long _dispatch;

        public void Start() => _dispatch = Stopwatch.GetTimestamp();

        public void End(int number, long? estimate, TokenUsage? usage, MiddlewareOutcome outcome)
        {
            if (_dispatch == 0) return;
            _attempts.Add(new(number, Stopwatch.GetElapsedTime(_dispatch), estimate, usage, outcome));
            _dispatch = 0;
        }

        public void Settled(Run run)
        {
            try
            {
                policy._observe(new(run.ThreadId, run.Id, run.Status, run.Failure, Stopwatch.GetElapsedTime(_start),
                    run.ModelCalls, run.ToolCalls, [.. _attempts]));
            }
            catch (Exception) { /* A sink failure cannot change committed work. */ }
        }
    }
}
