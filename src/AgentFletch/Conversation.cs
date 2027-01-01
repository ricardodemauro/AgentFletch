using System.Collections.Immutable;

namespace AgentFletch;

public sealed record AgentThread(Guid Id, string AgentId, long Revision, Guid? ActiveRunId);

public enum RunStatus { Created, Running, Completed, Failed, Cancelled, Interrupted }

/// <summary>Storage (5) is reserved for persisted compatibility. Commit failures propagate
/// to the caller because the runner cannot confirm settlement or emit RunEnded.</summary>
public enum RunFailure { Model, Tool, Limit, Timeout, Rejected, Storage, ContextLimit }

public sealed record Run(Guid Id, Guid ThreadId, string Input, RunStatus Status,
    int ModelCalls = 0, int ToolCalls = 0, RunFailure? Failure = null)
{
    public Guid? DeliveryId { get; init; }
    public Guid? ContinuationOf { get; init; }
}

public enum MessageRole { User, Assistant, Tool }

public sealed record TokenUsage(long? InputTokens, long? OutputTokens, long? TotalTokens);

public sealed record RunResult(Run Run, ImmutableArray<AgentMessage> Messages)
{
    public Guid? DetachedTaskId { get; init; }
    public HandoffChange? Handoff { get; init; }
    public TokenUsage? Usage { get; init; }
    public ImmutableArray<ToolRejected> Rejections { get; init; } = [];
}

public enum InvocationStatus { Pending, Executing, Rejected, Succeeded, Uncertain }

public sealed record ToolInvocation(Guid RunId, ToolCallBlock Call, InvocationStatus Status,
    DateTimeOffset RequestedUtc, DateTimeOffset? StartedUtc = null,
    DateTimeOffset? EndedUtc = null, ToolResultBlock? Result = null);

public sealed record ThreadSnapshot(AgentThread Thread, ImmutableArray<AgentMessage> Messages,
    ImmutableArray<Run> Runs)
{
    public Guid? LinkedRootId { get; init; }
    public HandoffState? Handoffs { get; init; }
    public ImmutableArray<ToolInvocation> Invocations { get; init; } = [];

    /// <summary>Pending inputs in FIFO order.</summary>
    public ImmutableArray<QueuedInput> PendingInputs { get; init; } = [];
}

public enum QueuedInputKind { Steering, FollowUp }

public sealed record QueuedInput(long Position, QueuedInputKind Kind, string Text, string? CommandId);

/// <summary>Run writes compare the expected revision and advance it atomically.
/// Reject stale revisions and conflicting leases without partial writes.</summary>
public interface IAgentStore
{
    /// <summary>True only for the same revision authority. A trusted store decorator must forward this check.</summary>
    bool OwnsRevisions(IAgentRevisionStore revisions) => ReferenceEquals(this, revisions);

    ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken);

    ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>Accept a fresh Created run as Running, acquiring the sole thread lease
    /// and appending the run and user input together.</summary>
    ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken cancellationToken);

    /// <summary>Advance only the first outstanding pending call to Executing,
    /// checking the active lease and revision before any external effect.</summary>
    ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long expectedRevision,
        string callId, CancellationToken cancellationToken);

    /// <summary>Assistant calls create ordered pending invocations. Each tool message
    /// settles the next invocation in the same transaction as the transcript update.
    /// Only the lease owner may update its run and append ordered messages.
    /// Commit a terminal status and release together only once outstanding work is safe.</summary>
    ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages, CancellationToken cancellationToken);
}
