using System.Collections.Immutable;

namespace AgentFletch;

public abstract record AgentEvent(Guid RunId);
public sealed record RunStarted(Run Run) : AgentEvent(Run.Id);
public sealed record MessageStarted(Guid RunId, MessageRole Role) : AgentEvent(RunId);
public sealed record TextDelta(Guid RunId, string Text) : AgentEvent(RunId)
{
    public int ContentIndex { get; init; }
    public TokenUsage? Usage { get; init; }
}
/// <summary>The complete message replaces any provisional deltas.</summary>
public sealed record MessageEnded(AgentMessage Message) : AgentEvent(Message.RunId)
{
    public TokenUsage? Usage { get; init; }
}
/// <summary>Executing checkpoint committed, immediately before dispatch. Cancellation can still prevent entry.</summary>
public sealed record ToolStarted(Guid RunId, string CallId, string Name) : AgentEvent(RunId)
{
    /// <summary>Resolves at the invocation boundary, false if cancelled before entry.</summary>
    public Task<bool> Dispatched { get; init; } = Task.FromResult(false);
}
/// <summary>Committed outcome of a started call, including uncertain errors.</summary>
public sealed record ToolEnded(Guid RunId, string CallId, string Result, bool IsError) : AgentEvent(RunId);
public sealed record QueueChanged(Guid RunId, ImmutableArray<string> Steering,
    ImmutableArray<string> FollowUp) : AgentEvent(RunId);
public sealed record RunError(Guid RunId, RunFailure Failure) : AgentEvent(RunId);
/// <summary>The sole terminal event, emitted after commit for any terminal status.</summary>
public sealed record RunEnded(RunResult Result) : AgentEvent(Result.Run.Id);

/// <summary>A proposal without a usable transcript pair, e.g. malformed provider
/// arguments. No invocation took place and no substitute arguments were created.</summary>
public sealed record ToolRejected(Guid RunId, string CallId, string Error) : AgentEvent(RunId);
