using System.Collections.Concurrent;
using System.Collections.Immutable;
using static AgentFletch.DelegationStatus;

namespace AgentFletch;

// Data-only snapshots. Immutable collections share unchanged pages across commits.
internal sealed record TaskLedger(LinkedTask Task, Guid Episode, int Depth, bool WorkerOwned,
    ImmutableArray<AgentMessage> FrozenHistory, int Questions = 0, bool Reserved = true, TaskOutcome? Closing = null)
{
    public TaskLink Link => Task.Link;
    public TaskLedger Set(DelegationStatus status, TaskQuestion? question = null) =>
        this with { Task = Task with { Status = status, OpenQuestion = question } };
}

internal sealed record TaskImage
{
    public string Policy { get; init; } = "";
    public long Sequence { get; init; }
    public ImmutableDictionary<Guid, TaskOwner> Owners { get; init; } = ImmutableDictionary<Guid, TaskOwner>.Empty;
    public ImmutableHashSet<Guid> Stops { get; init; } = [];
    public ImmutableHashSet<Guid> Holds { get; init; } = [];
    public ImmutableDictionary<Guid, string> Recoveries { get; init; } = ImmutableDictionary<Guid, string>.Empty;
    public ImmutableDictionary<Guid, TaskClearance> Clearances { get; init; } = ImmutableDictionary<Guid, TaskClearance>.Empty;
    public ImmutableDictionary<Guid, TaskDelivery> Published { get; init; } = ImmutableDictionary<Guid, TaskDelivery>.Empty;
    public ImmutableDictionary<Guid, (Guid Run, string Call)> Questions { get; init; } = ImmutableDictionary<Guid, (Guid, string)>.Empty;
    public long Version { get; init; }
    public long NextPosition { get; init; }
    public WakePolicy Wake { get; init; } = new();
    public bool Paused { get; init; }
    public ImmutableDictionary<Guid, TaskLedger> Nodes { get; init; } = ImmutableDictionary<Guid, TaskLedger>.Empty;
    public ImmutableDictionary<Guid, Guid> ByThread { get; init; } = ImmutableDictionary<Guid, Guid>.Empty;
    public ImmutableList<Guid> CreationOrder { get; init; } = [];
    public ImmutableList<Guid> AdmissionOrder { get; init; } = [];
    public ImmutableDictionary<Guid, TaskDelivery> Pending { get; init; } = ImmutableDictionary<Guid, TaskDelivery>.Empty;
    public ImmutableDictionary<Guid, DeliveryReceipt> Receipts { get; init; } = ImmutableDictionary<Guid, DeliveryReceipt>.Empty;
    public ImmutableDictionary<Guid, AnswerRecord> Answered { get; init; } = ImmutableDictionary<Guid, AnswerRecord>.Empty;
    public ImmutableHashSet<Guid> Authorized { get; init; } = [];
    public ImmutableHashSet<Guid> Retired { get; init; } = [];
    public ImmutableHashSet<Guid> Attached { get; init; } = [];
    public ImmutableHashSet<Guid> Requested { get; init; } = [];

    public TaskLedger? Owner(Guid thread) => ByThread.TryGetValue(thread, out var id) ? Nodes[id] : null;

    public bool CanReceive(TaskDelivery item, ThreadSnapshot root)
    {
        if (!Holds.IsEmpty)
            return false;
        var id = item.ToThreadId;
        var sender = Nodes[item.TaskId];
        if (id == root.Thread.Id)
        {
            if (sender.WorkerOwned && !Requested.Contains(item.DeliveryId) &&
                !(item.Kind == DeliveryKind.Question ? Wake.Clarification : Wake.Completion))
                return false;
            if (Paused || root.Thread.ActiveRunId != null || !root.PendingInputs.IsEmpty)
                return false;
        }
        else
        {
            var recipient = Owner(id)!;
            if (recipient.Task.Status == Ready)
                return sender == recipient && item.Kind is DeliveryKind.Start or DeliveryKind.Answer;
            if (recipient.Task.Status != WaitingForChild)
                return false;
        }
        return sender.Link.ParentThreadId == id && item.Kind switch
        {
            DeliveryKind.Question => sender.Task.OpenQuestion?.QuestionId == item.QuestionId,
            DeliveryKind.Result => sender.Reserved && sender.Task.Outcome != null,
            DeliveryKind.ContinueParent => sender.Task.ContinueParent,
            _ => false
        };
    }

    public TaskState Read(ThreadSnapshot root)
    {
        var pending = Pending.Values.OrderBy(d => d.ToThreadId).ThenBy(d => d.Position).ToImmutableArray();
        var tree = new LinkedState(Paused, [.. CreationOrder.Select(t => Nodes[t].Task)], pending,
            [.. pending.Where(d => CanReceive(d, root)).DistinctBy(d => d.ToThreadId)],
            [.. AdmissionOrder.Select(id => Receipts[id])]);
        return new(Version, Wake, tree, [.. Requested.Order()], [.. Authorized.Order()], [.. Retired.Order()]);
    }
}

// At most one thread update and one new child in a transition. A null
// expected version inserts the root. The gate and signals are process-local.
internal sealed record TaskChange(Guid RootId, long? ExpectedVersion, TaskImage Next,
    ThreadSnapshot? Expected = null, InputClaim? Claim = null, Run? Terminal = null,
    AgentMessage? Final = null, AgentThread? Create = null)
{
    public TaskImage? Previous { get; init; }
    public Guid Operation { get; init; } = Guid.NewGuid();
    public TaskRunObservation? Recovery { get; init; }
    public TaskRunObservation? Clearance { get; init; }
    public Guid? Authorization { get; init; }
    public ImmutableArray<AgentMessage> InterruptedPairs { get; init; } = [];
}

internal interface IAtomicTaskStore : IDelegationTaskStore
{
    TaskImage Load(Guid rootId);
    long Sequence(Guid rootId);
    bool Held(Guid rootId);
    bool Committed(Guid? rootId, Guid operation);
    ThreadSnapshot Snapshot(Guid id);
    bool TryCommit(TaskChange change, TaskSignals signals);
}

internal sealed class TaskSignals(WorkerDispatch? dispatch)
{
    public readonly Lock Gate = dispatch?.Gate ?? new();
    public readonly ChangeSignal Host = new();
    public void Pulse()
    {
        Host.Pulse();
        dispatch?.Signal.Pulse();
    }
}

public sealed partial class InMemoryAgentStore
{
    private sealed class TaskRoot(TaskSignals signals, TaskImage image)
    {
        public readonly TaskSignals Signals = signals;
        public TaskImage Image = image;
        public long Sequence = image.Sequence;
    }

    private readonly ConcurrentDictionary<Guid, Guid> _operations = new();
    private readonly ConcurrentDictionary<Guid, TaskRoot> _trees = new();

    public ValueTask<TaskState> ReadTasksAsync(Guid rootThreadId, CancellationToken token = default)
    {
        var root = _trees[rootThreadId];
        lock (root.Signals.Gate)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(root.Image.Read(_threads[rootThreadId].Snapshot));
        }
    }

    private void QueueChanged(ThreadSnapshot current)
    {
        if (current.LinkedRootId is Guid root)
        {
            var tree = _trees[root];
            tree.Sequence = checked(tree.Sequence + 1);
            tree.Signals.Pulse();
        }
    }

    long IAtomicTaskStore.Sequence(Guid rootId) => _trees[rootId].Sequence;
    bool IAtomicTaskStore.Held(Guid rootId) => !_trees[rootId].Image.Holds.IsEmpty;
    bool IAtomicTaskStore.Committed(Guid? rootId, Guid operation) =>
        _operations.TryGetValue(operation, out var root) && (rootId == null || root == rootId);

    TaskImage IAtomicTaskStore.Load(Guid rootId) => _trees[rootId].Image;
    ThreadSnapshot IAtomicTaskStore.Snapshot(Guid id) => _threads[id].Snapshot;

    bool IAtomicTaskStore.TryCommit(TaskChange change, TaskSignals signals)
    {
        lock (signals.Gate)
        {
            var id = change.RootId;
            var root = _trees.GetValueOrDefault(id);
            if (root?.Image.Version != change.ExpectedVersion || root != null && root.Signals != signals ||
                change.Next.Version != (change.ExpectedVersion ?? -1) + 1 ||
                root == null && change.Create?.Id != id ||
                change.Claim != null && (change.Terminal != null || change.Create != null))
                return false;
            var before = change.Expected;
            if (before != null)
            {
                var current = _threads[before.Thread.Id].Snapshot;
                if (before.LinkedRootId != id || current.LinkedRootId != id || before.Thread != current.Thread ||
                    !current.PendingInputs.SequenceEqual(before.PendingInputs))
                    return false;
                before = current;
            }
            ThreadSnapshot? next = null;
            if (change.Terminal is Run run)
            {
                if (before!.Thread.ActiveRunId != run.Id || run.ThreadId != before.Thread.Id)
                    return false;
                next = Advance(before, run, before.Thread.Revision, change.Final == null ? [] : [change.Final]);
            }
            if (change.Claim is InputClaim claim)
            {
                if (before!.Thread.ActiveRunId != null || claim.Lease.Id != before.Thread.Id ||
                    claim.Lease.Revision != before.Thread.Revision + 1 || claim.Lease.ActiveRunId != claim.Run.Id)
                    return false;
                next = ApplyClaim(before, claim);
            }
            if (!_operations.TryAdd(change.Operation, id))
                return false;
            if (change.Claim is { } admission && !_runOwners.TryAdd(admission.Run.Id, admission.Lease.Id))
            {
                _operations.TryRemove(change.Operation, out _);
                return false;
            }
            if (change.Create is AgentThread thread)
            {
                var conversation = new Conversation(thread, false, signals.Gate);
                conversation.Snapshot = conversation.Snapshot with { LinkedRootId = id };
                if (!_threads.TryAdd(thread.Id, conversation))
                {
                    _operations.TryRemove(change.Operation, out _);
                    return false;
                }
            }
            if (next != null)
                _threads[next.Thread.Id].Snapshot = next;
            if (root == null)
                _trees[id] = new(signals, change.Next);
            else
                root.Image = change.Next;
            _trees[id].Sequence = change.Next.Sequence;
            signals.Pulse();
            return true;
        }
    }
}
