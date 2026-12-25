using System.Collections.Immutable;

namespace AgentFletch;

public sealed record AgentThread(Guid Id, string AgentId, long Revision, Guid? ActiveRunId);

public enum RunStatus { Created, Running, Completed, Failed, Cancelled, Interrupted }

public enum RunFailure { Model, Tool, Limit, Timeout, Rejected, Storage }

public sealed record Run(Guid Id, Guid ThreadId, string Input, RunStatus Status,
    int ModelCalls = 0, int ToolCalls = 0, RunFailure? Failure = null);

public enum MessageRole { User, Assistant, Tool }

public sealed record TokenUsage(long? InputTokens, long? OutputTokens, long? TotalTokens);

public sealed record RunResult(Run Run, ImmutableArray<AgentMessage> Messages)
{
    public TokenUsage? Usage { get; init; }
}

public sealed record ThreadSnapshot(AgentThread Thread, ImmutableArray<AgentMessage> Messages,
    ImmutableArray<Run> Runs)
{
    /// <summary>Pending inputs in FIFO order. Queue mutations are reserved for a later milestone.</summary>
    public ImmutableArray<QueuedInput> PendingInputs { get; init; } = [];
}

public enum QueuedInputKind { Steering, FollowUp }

public sealed record QueuedInput(long Position, QueuedInputKind Kind, string Text, string? CommandId);

/// <summary>Writes compare the expected revision and advance it atomically.
/// Reject stale revisions and conflicting leases without partial writes.</summary>
public interface IAgentStore
{
    ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken);

    ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>Accept a fresh Created run as Running, acquiring the sole thread lease
    /// and appending the run and user input together.</summary>
    ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken cancellationToken);

    /// <summary>Only the lease owner may update its run and append ordered messages.
    /// Commit a terminal status and release together only once outstanding work is safe.</summary>
    ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages, CancellationToken cancellationToken);
}
