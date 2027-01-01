using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Accepted input is bounded by MaxInputChars. Treat it as sensitive.</summary>
public sealed class RunContext(Guid threadId, Guid runId, string input)
{
    public Guid ThreadId { get; } = threadId;
    public Guid RunId { get; } = runId;
    /// <summary>Host input carries no interactive user consent.</summary>
    public bool IsHostInitiated { get; internal init; }
    public Guid? DeliveryId { get; init; }
    public Guid? ContinuationOf { get; init; }
    public string Input { get; } = input;
}

public sealed record ModelContext(RunContext Run, int CallNumber, float? Temperature);
public sealed record ToolCallContext(ToolContext Tool, ToolCallBlock Call);

public enum MiddlewareOutcome { Succeeded, Rejected, Failed, Cancelled, Interrupted }

public delegate ValueTask AfterCall(MiddlewareOutcome outcome, CancellationToken cancellationToken);

public delegate void RunNext(AfterCall? after = null);
public delegate void ModelNext(IChatClient? client = null, float? temperature = null,
    bool retryOnce = false, AfterCall? after = null);
public delegate void ToolNext(JsonElement? arguments = null, AfterCall? after = null);

public delegate ValueTask RunMiddleware(RunContext context, RunNext next, CancellationToken cancellationToken);
public delegate ValueTask ModelMiddleware(ModelContext context, ModelNext next, CancellationToken cancellationToken);
public delegate ValueTask ToolMiddleware(ToolCallContext context, ToolNext next, CancellationToken cancellationToken);

/// <summary>First registered is outermost. Call next once to continue after returning,
/// or omit it to deny. The runner awaits registered after callbacks in reverse order.</summary>
public sealed class AgentMiddleware(IEnumerable<RunMiddleware>? run = null,
    IEnumerable<ModelMiddleware>? model = null, IEnumerable<ToolMiddleware>? tool = null)
{
    public ImmutableArray<RunMiddleware> Run { get; } = Snapshot(run);
    public ImmutableArray<ModelMiddleware> Model { get; } = Snapshot(model);
    public RunTelemetryMiddleware? Telemetry { get; init; }
    public SensitiveDataMiddleware? SensitiveData { get; init; }
    public ToolPolicyMiddleware? ToolPolicy { get; init; }
    public ToolErrorMiddleware? ToolErrors { get; init; }
    public LoopDetectionMiddleware? LoopDetection { get; init; }
    public ContextBudgetMiddleware? ContextBudget { get; init; }
    public ConversationSummaryMiddleware? ConversationSummary { get; init; }
    public ClearOldToolResultsMiddleware? ClearOldToolResults { get; init; }
    public ToolResultLimitMiddleware? ToolResultLimit { get; init; }
    public ImmutableArray<ToolMiddleware> Tool { get; } = Snapshot(tool);

    private static ImmutableArray<T> Snapshot<T>(IEnumerable<T>? source) where T : Delegate
    {
        var items = source?.ToImmutableArray() ?? [];
        foreach (var item in items)
            ArgumentNullException.ThrowIfNull(item);
        return items;
    }
}

// The runner owns dispatch. Even a racing or retained next can only submit
// one decision while its own callback is active. No background work escapes.
internal sealed class MiddlewareScope(CancellationToken stop)
{
    private readonly Stack<AfterCall> _after = new();
    public bool CallbackFailed { get; private set; }
    public MiddlewareOutcome Outcome { get; private set; } = MiddlewareOutcome.Succeeded;

    public async ValueTask<bool> EnterAsync(Func<Action<AfterCall?, Action?>, ValueTask> invoke)
    {
        var gate = new Lock();
        bool closed = false, called = false, accepted = false;
        try
        {
            stop.ThrowIfCancellationRequested();
            await invoke((after, apply) =>
            {
                lock (gate)
                {
                    if (closed || called)
                        throw new InvalidOperationException("Continuation already used or expired.");
                    called = true;
                    apply?.Invoke();
                    accepted = true;
                    if (after != null)
                        _after.Push(after);
                }
            });
        }
        catch (Exception)
        {
            Outcome = MiddlewareOutcome.Failed;
        }
        finally
        {
            lock (gate)
                closed = true;
        }
        if (stop.IsCancellationRequested)
            Outcome = MiddlewareOutcome.Cancelled;
        else if (!accepted && Outcome == MiddlewareOutcome.Succeeded)
            Outcome = called ? MiddlewareOutcome.Failed : MiddlewareOutcome.Rejected;
        return Outcome == MiddlewareOutcome.Succeeded;
    }

    public async ValueTask<MiddlewareOutcome> ExitAsync(MiddlewareOutcome outcome)
    {
        while (_after.TryPop(out var after))
        {
            try
            {
                await after(stop.IsCancellationRequested ? MiddlewareOutcome.Cancelled : outcome, stop);
            }
            catch (Exception)
            {
                CallbackFailed = true;
                if (outcome != MiddlewareOutcome.Interrupted)
                    outcome = MiddlewareOutcome.Failed;
            }
        }
        return stop.IsCancellationRequested ? MiddlewareOutcome.Cancelled : outcome;
    }
}
