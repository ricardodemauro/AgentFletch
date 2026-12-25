using System.Collections.Immutable;

namespace AgentFletch.ChatFixtureTests;

internal sealed class GatedStore(IQueuedAgentStore inner) : IQueuedAgentStore
{
    public Func<CancellationToken, Task>? BeforeStart { get; init; }
    public Func<CancellationToken, Task>? AfterStart { get; init; }
    public bool RejectTerminal { get; init; }
    public Func<Task>? AfterClaim { get; init; }
    public Func<Task>? AfterRead { get; set; }

    public async ValueTask<ThreadSnapshot> ReadAsync(Guid id, CancellationToken token)
    {
        var snapshot = await inner.ReadAsync(id, token);
        if (AfterRead is { } action)
        {
            AfterRead = null;
            await action();
        }
        return snapshot;
    }

    public async ValueTask<AgentThread> StartRunAsync(Run run, long revision, CancellationToken token)
    {
        if (BeforeStart != null)
            await BeforeStart(token);
        var lease = await inner.StartRunAsync(run, revision, token);
        if (AfterStart != null)
            await AfterStart(token);
        return lease;
    }

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken token) =>
        inner.CreateThreadAsync(agentId, token);

    public ValueTask<AgentThread> CommitAsync(Run run, long revision, ImmutableArray<AgentMessage> messages, CancellationToken token) =>
        RejectTerminal && run.Status != RunStatus.Running ? throw new IOException() :
        inner.CommitAsync(run, revision, messages, token);

    public ValueTask<AgentThread> BeginToolAsync(Guid id, Guid run, long revision, string call, CancellationToken token) =>
        inner.BeginToolAsync(id, run, revision, call, token);

    public ValueTask<InputClaim?> StartNextAsync(Guid id, long revision, QueueModes modes, RunLimits limits, CancellationToken token) =>
        inner.StartNextAsync(id, revision, modes, limits, token);

    public async ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final, QueueMode mode, RunLimits limits, CancellationToken token)
    {
        var claim = await inner.SteerAsync(run, revision, final, mode, limits, token);
        if (claim != null && AfterClaim != null)
            await AfterClaim();
        return claim;
    }

    public ValueTask<QueuedInput> EnqueueAsync(Guid id, string agent, QueuedInputKind kind, string text, string? commandId,
        RunLimits limits, CancellationToken token) => inner.EnqueueAsync(id, agent, kind, text, commandId, limits, token);

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid id, CancellationToken token) =>
        inner.ClearQueueAsync(id, token);

    public ValueTask<QueuedInput> EnqueueAsync(Guid id, string agent, QueuedInputKind kind, string text, string? commandId,
        RunLimits limits, QueueCondition condition, CancellationToken token) => inner.EnqueueAsync(id, agent, kind, text, commandId, limits, condition, token);

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid id, QueueCondition condition, CancellationToken token) =>
        inner.ClearQueueAsync(id, condition, token);
}
