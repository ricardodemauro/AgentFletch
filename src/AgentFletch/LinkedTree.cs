using System.Collections.Immutable;
using System.Text.Json;
using static AgentFletch.DelegationStatus;
using static AgentFletch.LinkedPolicy;

namespace AgentFletch;

internal sealed class LinkedTurn(LinkedTree tree, ThreadSnapshot snapshot, InputClaim claim,
    AgentDefinition agent, LinkedHistory history, Guid episode, bool atQueueCap)
{
    public LinkedTree Tree { get; } = tree;
    public ThreadSnapshot Snapshot { get; } = snapshot;
    public InputClaim Claim { get; } = claim;
    public AgentDefinition Agent { get; } = agent;
    public LinkedHistory History { get; } = history;
    public Guid Episode { get; } = episode;
    public bool AtQueueCap { get; } = atQueueCap;
    public CancellationTokenSource Stop { get; } = new();
    public bool Aborted { get; set; }
    public ToolCallBlock? Control { get; set; }
}

// One tree per root. All mutable fields (including node state) belong to the shared
// conversation lock. No application callbacks, token signaling or awaits under it.
internal sealed partial class LinkedTree
{
    private sealed class Node(LinkedTask task, Guid episode, int depth)
    {
        public LinkedTask Task = task;
        public TaskLink Link => Task.Link;
        public readonly Guid Episode = episode;
        public readonly int Depth = depth;
        public int Questions;
        public bool Reserved = true;
        public TaskOutcome? Closing;
        public void Set(DelegationStatus status, TaskQuestion? question = null) =>
            Task = Task with { Status = status, OpenQuestion = question };
    }

    private readonly Lock _gate = new();
    private readonly ILinkedStore _store;
    private readonly LinkedPolicy _policy;
    private readonly Dictionary<Guid, Node> _nodes = [];
    private readonly Dictionary<Guid, Node> _byThread = [];
    private readonly Dictionary<Guid, LinkedTurn> _active = [];
    private readonly Dictionary<Guid, TaskDelivery> _pending = [];
    private readonly Dictionary<Guid, DeliveryReceipt> _receipts = [];
    private readonly HashSet<Guid> _retired = [];
    private readonly Dictionary<Guid, TaskQuestion> _answered = [];
    private readonly HashSet<Guid> _attached = [];
    private long _position;
    private bool _paused;

    public AgentThread Root { get; }

    public LinkedTree(ILinkedStore store, LinkedPolicy policy, string agentId)
    {
        _store = store;
        _policy = policy;
        CheckNames(policy.Registry.Get(agentId).Definition);
        Root = new(Guid.NewGuid(), agentId, 0, null);
        _store.Add(Root, Root.Id, _gate);
    }

    private IEnumerable<Node> Children(Guid parent) =>
        _nodes.Values.Where(n => n.Link.ParentThreadId == parent && n.Reserved);

    private bool HasCapacity(Guid episode, int depth, int slots = 0, int creations = 0) =>
        depth < _policy.Limits.MaxDepth &&
        _nodes.Values.Count(n => n.Reserved) + slots < _policy.Limits.MaxOpenTasks &&
        _nodes.Values.Count(n => n.Episode == episode) + creations < _policy.Limits.MaxTasksPerEpisode;

    private bool CanReceive(TaskDelivery item)
    {
        var id = item.ToThreadId;
        if (_active.ContainsKey(id))
            return false;
        var sender = _nodes[item.TaskId];
        if (id == Root.Id)
        {
            if (_paused || !_store.Snapshot(id).PendingInputs.IsEmpty)
                return false;
        }
        else
        {
            var recipient = _byThread[id];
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

    private TaskDelivery? First(Guid id) =>
        _pending.Values.Where(d => d.ToThreadId == id && CanReceive(d)).MinBy(d => d.Position);

    public bool Contains(Guid key)
    {
        lock (_gate)
            return _nodes.ContainsKey(key) || _pending.ContainsKey(key) ||
                _receipts.ContainsKey(key) || _retired.Contains(key);
    }

    public LinkedState Read(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var pending = _pending.Values.OrderBy(d => d.ToThreadId).ThenBy(d => d.Position).ToImmutableArray();
            return new(_paused, [.. _nodes.Values.Select(n => n.Task)], pending,
                [.. pending.Where(CanReceive).DistinctBy(d => d.ToThreadId)], [.. _receipts.Values]);
        }
    }

    private DeliveryReceipt? QuestionReceipt(Node node) => node.Task.OpenQuestion is { } q
        ? _receipts.Values.FirstOrDefault(r => r.Delivery.Kind == DeliveryKind.Question &&
            r.Delivery.TaskId == node.Link.TaskId && r.Delivery.QuestionId == q.QuestionId)
        : null;

    public LinkedTurn? Admit(AgentDefinition? agent, string? input, Guid? delivery, long revision,
        Guid? previousEpisode, QueueModes modes, bool atQueueCap, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            TaskDelivery? item = null;
            if (delivery is Guid key)
            {
                if (_receipts.ContainsKey(key) || _retired.Contains(key))
                    return null;
                item = _pending[key];
                if (First(item.ToThreadId) != item)
                    throw new InvalidOperationException("Delivery is not eligible.");
            }
            var id = item?.ToThreadId ?? Root.Id;
            var before = _store.Snapshot(id);
            var owner = _policy.Registry.Get(before.Thread.AgentId).Definition;
            var node = _byThread.GetValueOrDefault(id);
            var source = item == null ? null : _nodes[item.TaskId];
            var episode = source?.Episode ?? previousEpisode ?? Guid.NewGuid();
            bool draining = item == null && input == null;
            if (item == null && (owner != agent || before.Thread.Revision != revision ||
                before.Thread.ActiveRunId != null || _paused && (!draining || previousEpisode != null) ||
                input != null && First(id) != null))
                throw new InvalidOperationException("Incompatible parent admission.");

            var history = Project(id, item);
            var effective = _policy.Configure(owner,
                HasCapacity(episode, node?.Depth ?? 0, slots: item?.Kind == DeliveryKind.Result ? -1 : 0),
                node != null && node.Questions < _policy.Limits.MaxQuestionsPerTask,
                item?.Kind == DeliveryKind.Question || Children(id).Any(c => QuestionReceipt(c) != null),
                call => ValidateControl(id, call));
            var data = item == null ? input : item.Kind == DeliveryKind.Start ? Brief(source!.Task.Brief) : Serialize(item);
            var run = data == null ? null : new Run(Guid.NewGuid(), id, data, RunStatus.Created) { DeliveryId = delivery };
            var claim = _store.Claim(id, before.Thread.Revision, run, modes, owner.Limits, token);
            if (draining)
                _paused = false;
            if (claim == null)
                return null;
            if (id == Root.Id)
                _attached.RemoveWhere(t => t != item?.TaskId && _nodes[t].Task.ContinueParent);
            if (item != null)
            {
                _pending.Remove(item.DeliveryId);
                _receipts.Add(item.DeliveryId, new(item, claim.Run.Id, RunStatus.Running, null));
                if (item.Kind == DeliveryKind.Result)
                    source!.Reserved = false;
                else if (id == Root.Id && source!.Task.Outcome == null)
                    _attached.Add(item.TaskId);
                node?.Set(Running);
            }
            var turn = new LinkedTurn(this, before, claim, effective, history, episode, atQueueCap);
            _active.Add(id, turn);
            return turn;
        }
    }

    private LinkedHistory Project(Guid id, TaskDelivery? item)
    {
        List<string> required = [];
        ImmutableArray<AgentMessage> shared = [];
        Dictionary<Guid, string> prior = [];
        HashSet<Guid> pinned = [];
        if (_byThread.TryGetValue(id, out var node))
        {
            required.Add(Assignment(node.Task.Brief));
            var messages = _store.Snapshot(node.Link.ParentThreadId).Messages;
            shared = [.. node.Task.SharedUserOrdinals.SelectMany(i =>
                new[] { messages[checked((int)i)], messages[checked((int)i + 1)] })];
        }
        foreach (var child in Children(id))
        {
            var receipt = QuestionReceipt(child);
            if (receipt == null || receipt.Status == RunStatus.Failed && receipt.Failure == RunFailure.Rejected)
                continue;
            pinned.Add(receipt.RunId);
            required.Add(Assignment(child.Task.Brief));
            required.Add(Label(Serialize(receipt.Delivery)));
        }
        if (item is { Kind: not DeliveryKind.Start })
        {
            if (item.Kind == DeliveryKind.Answer)
                required.Add(Label(JsonSerializer.Serialize(_answered[item.QuestionId!.Value], ToolDescriptor.Json)));
            else
                required.Add(Assignment(_nodes[item.TaskId].Task.Brief));
            required.Add(Label(Serialize(item)));
        }
        foreach (var run in _store.Snapshot(id).Runs)
            if (run.DeliveryId is Guid key && !pinned.Contains(run.Id) &&
                _receipts[key].Delivery.Kind != DeliveryKind.Start)
                prior.Add(run.Id, Label(run.Input));
        return new(required.Count == 0 ? null : string.Join('\n', required), shared, prior);
    }

    // Called after strict descriptor binding, including on every rewritten argument set.
    private bool ValidateControl(Guid id, ToolCallBlock call)
    {
        lock (_gate)
        {
            var turn = _active[id];
            var node = _byThread.GetValueOrDefault(id);
            if (turn.Aborted)
                return false;
            if (call.Name == LinkedPolicy.Delegate)
            {
                var input = _policy.ParseDelegate(turn.Agent.Id, call);
                var target = _policy.Registry.Get(input.TargetId).Definition;
                var depth = (node?.Depth ?? 0) + 1;
                var next = _policy.Configure(target, HasCapacity(turn.Episode, depth, slots: 1, creations: 1),
                    true, false, _ => false);
                InputQueue.Validate(Brief(input.Brief), target.Limits);
                var minimum = new TaskDelivery(default, default, id, long.MaxValue, DeliveryKind.Result, null,
                    null, new(Failed, null, RunFailure.Limit));
                return ModelHistory.Available(next, Assignment(input.Brief)) >= 0 &&
                    Fits(turn.Agent, minimum, Assignment(input.Brief));
            }
            if (call.Name == Ask && node != null)
            {
                var question = call.Arguments.Deserialize<AskInput>(ToolDescriptor.Json)!;
                ArgumentException.ThrowIfNullOrWhiteSpace(question.Text);
                var parent = node.Link.ParentThreadId;
                var target = _policy.Registry.Get(_store.Snapshot(parent).Thread.AgentId).Definition;
                var next = _policy.Configure(target, HasCapacity(turn.Episode, node.Depth - 1),
                    parent != Root.Id, true, _ => false);
                return node.Questions < _policy.Limits.MaxQuestionsPerTask &&
                    Fits(next, new(default, node.Link.TaskId, parent, long.MaxValue, DeliveryKind.Question,
                        Guid.Empty, question.Text, null), Assignment(node.Task.Brief));
            }
            var reply = call.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!;
            ArgumentException.ThrowIfNullOrWhiteSpace(reply.Text);
            if (!CanAnswer(id, reply))
                return false;
            var child = _nodes[reply.TaskId];
            var recipient = _policy.Registry.Get(child.Link.TargetId).Definition;
            var effective = _policy.Configure(recipient, HasCapacity(child.Episode, child.Depth),
                child.Questions < _policy.Limits.MaxQuestionsPerTask,
                Children(child.Link.ChildThreadId).Any(c => QuestionReceipt(c) != null), _ => false);
            return Fits(effective, new(default, reply.TaskId, child.Link.ChildThreadId, long.MaxValue,
                DeliveryKind.Answer, reply.QuestionId, reply.Text, null),
                Assignment(child.Task.Brief) + "\n" + Label(JsonSerializer.Serialize(child.Task.OpenQuestion, ToolDescriptor.Json)));
        }
    }

    private bool CanAnswer(Guid id, AnswerInput input) =>
        _nodes.TryGetValue(input.TaskId, out var child) && child.Link.ParentThreadId == id &&
        child.Task.OpenQuestion?.QuestionId == input.QuestionId && QuestionReceipt(child) != null;

    private static bool Fits(AgentDefinition agent, TaskDelivery delivery, string assignment)
    {
        var data = Serialize(delivery);
        return data.Length <= agent.Limits.MaxInputChars &&
            System.Text.Encoding.UTF8.GetByteCount(data) <= agent.Limits.MaxInputBytes &&
            ModelHistory.Available(agent, assignment + "\n" + Label(data)) >= 0;
    }
}
