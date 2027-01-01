using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AgentFletch;

public sealed record ModelMeasurement(int Number, TimeSpan Elapsed, long? EstimatedInputTokens,
    TokenUsage? ReportedUsage, MiddlewareOutcome Outcome);

/// <summary>Committed invocation receipt. Succeeded describes invocation only,
/// including tools that successfully return a typed refusal.</summary>
public sealed record ToolMeasurement(string CallHash, string ToolHash, bool Dispatched,
    InvocationStatus Status, string? Reason);

public sealed record RunMeasurement(Guid ThreadId, Guid RunId, RunStatus Status, RunFailure? Failure,
    TimeSpan Elapsed, int ModelCalls, int ToolCalls, ImmutableArray<ModelMeasurement> Attempts)
{
    public string? AgentHash { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? DeliveryId { get; init; }
    public ImmutableArray<ToolMeasurement> Receipts { get; init; } = [];
}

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
        private readonly List<ToolMeasurement> _receipts = [];

        // Provider IDs and even registered names can carry arbitrary text.
        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        public void Receipt(ToolCallBlock call, bool dispatched, InvocationStatus status, string? rejection = null)
        {
            try
            {
                // Only runner-generated refusals enter here. Never inspect a native result.
                var reason = status switch
                {
                    InvocationStatus.Uncertain => "uncertain_effect",
                    InvocationStatus.Rejected => rejection is "invalid_arguments" or "permission_denied" or
                        "skill_not_loaded" or "unknown_tool" or "skipped" or "no_progress" or "dispatch_stopped" ? rejection : "rejected",
                    _ => null
                };
                _receipts.Add(new(Hash(call.CallId), Hash(call.Name), dispatched, status, reason));
            }
            catch (Exception) { /* Diagnostic failure cannot interrupt dispatch or settlement. */ }
        }

        public void Start() => _dispatch = Stopwatch.GetTimestamp();

        public void End(int number, long? estimate, TokenUsage? usage, MiddlewareOutcome outcome)
        {
            if (_dispatch == 0) return;
            _attempts.Add(new(number, Stopwatch.GetElapsedTime(_dispatch), estimate, usage, outcome));
            _dispatch = 0;
        }

        public void Settled(Run run, string agentId, Guid? taskId)
        {
            try
            {
                policy._observe(new(run.ThreadId, run.Id, run.Status, run.Failure, Stopwatch.GetElapsedTime(_start),
                    run.ModelCalls, run.ToolCalls, [.. _attempts])
                {
                    AgentHash = Hash(agentId),
                    TaskId = taskId,
                    DeliveryId = run.DeliveryId,
                    Receipts = [.. _receipts]
                });
            }
            catch (Exception) { /* A sink failure cannot change committed work. */ }
        }
    }
}
