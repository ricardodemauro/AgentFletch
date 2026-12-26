using System.Collections.Immutable;
using System.Collections.Concurrent;

namespace AgentFletch;

public sealed record LinkedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record LinkedLimits(int MaxDepth = 1, int MaxOpenTasks = 4,
    int MaxTasksPerEpisode = 8, int MaxQuestionsPerTask = 4);
public sealed record TaskBrief(string Objective, string RelevantContext, string PriorDecisions,
    string Constraints, string ExpectedResult);
public enum DelegationMode { Linked }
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

    private AgentRunner(ILinkedStore store, LinkedPolicy policy) : this(store) => _linked = policy;

    public static AgentRunner CreateLinked(IQueuedAgentStore store, AgentRegistry registry,
        IEnumerable<LinkedRoute> routes, LinkedLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store is not ILinkedStore capable)
            throw new NotSupportedException("Atomic linked admissions required.");
        return new(capable, new LinkedPolicy(registry, routes, limits ?? new()));
    }

    private AgentThread CreateRoot(string agentId)
    {
        var tree = new LinkedTree((ILinkedStore)_store, _linked!, agentId);
        _roots.TryAdd(tree.Root.Id, tree);
        return tree.Root;
    }

    private LinkedTree Tree(Guid id, Guid? correlation = null)
    {
        if (_linked == null || !_roots.TryGetValue(id, out var tree))
            throw new InvalidOperationException("Expected a linked root owned by this runner.");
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

// Only called under the tree's gate, shared with conversation checkpoints and queue writes.
internal interface ILinkedStore : IQueuedAgentStore
{
    void Add(AgentThread thread, Guid root, Lock gate);
    ThreadSnapshot Snapshot(Guid id);
    InputClaim? Claim(Guid id, long revision, Run? run, QueueModes modes, RunLimits limits, CancellationToken token);
    void Finish(Run run, long revision, AgentMessage? final);
}

public sealed partial class InMemoryAgentStore
{
    void ILinkedStore.Add(AgentThread thread, Guid root, Lock gate)
    {
        var conversation = new Conversation(thread, false, gate);
        conversation.Snapshot = conversation.Snapshot with { LinkedRootId = root };
        if (!_threads.TryAdd(thread.Id, conversation))
            throw new InvalidOperationException("Duplicate thread ID.");
    }

    ThreadSnapshot ILinkedStore.Snapshot(Guid id) => _threads[id].Snapshot;

    InputClaim? ILinkedStore.Claim(Guid id, long revision, Run? run, QueueModes modes, RunLimits limits, CancellationToken token)
        => Start(id, revision, run, modes, limits, token, linked: true);

    void ILinkedStore.Finish(Run run, long revision, AgentMessage? final)
    {
        var conversation = _threads[run.ThreadId];
        if (conversation.Snapshot.Thread.ActiveRunId != run.Id || conversation.Snapshot.Thread.Revision != revision)
            throw new InvalidOperationException("Stale linked settlement.");
        conversation.Snapshot = Advance(conversation.Snapshot, run, revision, final == null ? [] : [final]);
    }
}
