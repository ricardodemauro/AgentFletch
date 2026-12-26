using System.Collections.Immutable;
using System.Collections.Concurrent;

namespace AgentFletch;

public sealed record LinkedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record LinkedLimits(int MaxDepth = 1, int MaxOpenTasks = 4,
    int MaxTasksPerEpisode = 8, int MaxQuestionsPerTask = 4);
public sealed record TaskBrief(string Objective, string RelevantContext, string PriorDecisions,
    string Constraints, string ExpectedResult);
public enum DelegationMode { Linked, Detached }
public sealed record TaskLink(Guid TaskId, DelegationMode Mode, Guid RootThreadId,
    Guid? ParentTaskId, Guid ParentThreadId, Guid ParentRunId,
    string CallId, Guid ChildThreadId, string TargetId);
public enum DelegationStatus
{
    Ready, Running, WaitingForParent, WaitingForChild,
    Cancelling, Completed, Failed, Cancelled, Interrupted
}
public sealed record TaskQuestion(Guid QuestionId, string Text);
public sealed record TaskOutcome(DelegationStatus Status, string? Text, RunFailure? Failure);
public enum DeliveryKind { Start, ContinueParent, Question, Answer, Result }
public sealed record TaskDelivery(Guid DeliveryId, Guid TaskId, Guid ToThreadId,
    long Position, DeliveryKind Kind, Guid? QuestionId, string? Text, TaskOutcome? Outcome);
public sealed record LinkedTask(TaskLink Link, bool ContinueParent, TaskBrief Brief,
    ImmutableArray<long> SharedUserOrdinals, DelegationStatus Status,
    TaskQuestion? OpenQuestion, TaskOutcome? Outcome);
public sealed record DeliveryReceipt(TaskDelivery Delivery, Guid RunId,
    RunStatus Status, RunFailure? Failure);
public sealed record LinkedState(bool Paused, ImmutableArray<LinkedTask> Tasks,
    ImmutableArray<TaskDelivery> Pending, ImmutableArray<TaskDelivery> Eligible,
    ImmutableArray<DeliveryReceipt> Receipts);

public interface ILinkedReader
{
    ValueTask<LinkedState> ReadLinkedAsync(Guid rootThreadId, CancellationToken token = default);
}

public sealed partial class AgentRunner : ILinkedReader
{
    private readonly LinkedPolicy? _linked;
    private readonly ConcurrentDictionary<Guid, LinkedTree> _roots = new();

    private AgentRunner(IAtomicTaskStore store, LinkedPolicy policy, HandoffPolicy? handoff = null) : this(store)
    {
        _linked = policy;
        _policy = handoff;
        if (policy.Delegating)
            _dispatch = new();
    }

    public static AgentRunner CreateLinked(IQueuedAgentStore store, AgentRegistry registry,
        IEnumerable<LinkedRoute> routes, LinkedLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store is not IAtomicTaskStore capable)
            throw new NotSupportedException("Atomic linked admissions required.");
        return new(capable, new LinkedPolicy(registry, routes, limits ?? new()));
    }

    private AgentThread CreateRoot(string agentId)
    {
        var tree = new LinkedTree((IAtomicTaskStore)_store, _linked!, agentId, _dispatch);
        _roots.TryAdd(tree.Root.Id, tree);
        return tree.Root;
    }

    private LinkedTree Tree(Guid id, Guid? correlation = null)
    {
        if (_linked == null || !_roots.TryGetValue(id, out var tree))
            throw new InvalidOperationException("Expected a linked root owned by this runner.");
        tree.EnsureAvailable();
        if (correlation is Guid key && !tree.Contains(key) &&
            _roots.Values.Any(other => other != tree && other.Contains(key)))
            throw new InvalidOperationException("Correlation belongs to another root.");
        return tree;
    }

    public ValueTask<LinkedState> ReadLinkedAsync(Guid rootThreadId, CancellationToken token = default)
        => ValueTask.FromResult(Tree(rootThreadId).Read(token));

    public IAsyncEnumerable<AgentEvent> DeliverAsync(Guid rootThreadId, Guid deliveryId,
        CancellationToken cancellationToken = default) =>
        EpisodeAsync(null, rootThreadId, null, cancellationToken, delivery: deliveryId);

    public ValueTask<bool> CancelLinkedAsync(Guid rootThreadId, Guid taskId,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Tree(rootThreadId, taskId).Cancel(taskId, cancellationToken));

    public ValueTask<bool> AbortLinkedAsync(Guid rootThreadId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Tree(rootThreadId).Cancel(null, cancellationToken));
}
