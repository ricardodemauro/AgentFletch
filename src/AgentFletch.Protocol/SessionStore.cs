using System.Collections.Immutable;

namespace AgentFletch.Protocol;

// Order queue claims with command acknowledgements. The runner can commit a
// claim before the consumer sees QueueChanged. Publishing that delayed snapshot
// could resurrect inputs cleared meanwhile or hide a more recent enqueue.
internal sealed class SessionStore(IQueuedAgentStore store, PiSession session) : IQueuedAgentStore
{
    public bool OwnsRevisions(IAgentRevisionStore revisions) => store.OwnsRevisions(revisions);

    // Only the first MoveNext of an explicit drain already holds Gate. Consume this
    // once, before any model dispatch. Later automatic claims acquire Gate normally.
    internal CancellationToken? Admission { get; set; }

    public ValueTask<InputClaim?> StartNextAsync(Guid threadId, long revision, QueueModes modes,
        RunLimits limits, CancellationToken token)
    {
        if (Admission is { } admission)
        {
            Admission = null;
            return ClaimUnderGateAsync(() => store.StartNextAsync(threadId, revision, session.Modes, limits, admission));
        }
        return ClaimAsync(() => store.StartNextAsync(threadId, revision, session.Modes, limits, token), token);
    }

    public ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final,
        QueueMode mode, RunLimits limits, CancellationToken token) =>
        ClaimAsync(() => store.SteerAsync(run, revision, final, session.Modes.Steering, limits, token), token);

    private async ValueTask<InputClaim?> ClaimAsync(Func<ValueTask<InputClaim?>> claim, CancellationToken token)
    {
        await session.Gate.WaitAsync(token);
        try { return await ClaimUnderGateAsync(claim); }
        finally { session.Gate.Release(); }
    }

    private async ValueTask<InputClaim?> ClaimUnderGateAsync(Func<ValueTask<InputClaim?>> claim)
    {
        var result = await claim();
        if (result != null)
            session.Claimed(result);
        return result;
    }

    public ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind, string text,
        string? commandId, RunLimits limits, CancellationToken token) =>
        store.EnqueueAsync(threadId, agentId, kind, text, commandId, limits, token);

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, CancellationToken token) =>
        store.ClearQueueAsync(threadId, token);

    public ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind, string text,
        string? commandId, RunLimits limits, QueueCondition condition, CancellationToken token) =>
        store.EnqueueAsync(threadId, agentId, kind, text, commandId, limits, condition, token);

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, QueueCondition condition, CancellationToken token) =>
        store.ClearQueueAsync(threadId, condition, token);

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken token) =>
        store.CreateThreadAsync(agentId, token);

    public ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken token) =>
        store.ReadAsync(threadId, token);

    public ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken token) =>
        store.StartRunAsync(run, expectedRevision, token);

    public ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long expectedRevision,
        string callId, CancellationToken token) =>
        store.BeginToolAsync(threadId, runId, expectedRevision, callId, token);

    public ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages, CancellationToken token) =>
        store.CommitAsync(run, expectedRevision, messages, token);
}
