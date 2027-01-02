using System.Text.Json;
using static AgentFletch.DelegationStatus;
using static AgentFletch.LinkedPolicy;

namespace AgentFletch;

// A dispatcher fault still needs reporting even when the exact terminal
// write was independently confirmed under the admission gate.
internal sealed class SettledDeliveryException(Guid runId, Exception cause)
    : Exception("Lost acknowledgement of a settled delivery.", cause)
{
    internal Guid RunId => runId;
}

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
    public Guid? SourceTaskId { get; init; }
    public Guid? DetachedTaskId { get; set; }
    public object? Generation { get; init; }
    public bool WorkerOwned { get; init; }
    public bool Aborted { get; set; }
    public ToolCallBlock? Control { get; set; }
}

// One tree per root. All mutable fields (including node state) belong to the shared
// conversation lock. No application callbacks, token signaling or awaits under it.
internal sealed partial class LinkedTree
{
    private readonly TaskSignals _signals;
    private Lock _gate => _signals.Gate;
    private readonly WorkerDispatch? _dispatch;
    private readonly IAtomicTaskStore? _store;
    private readonly LinkedPolicy _policy;
    private Dictionary<Guid, LinkedTurn> _active = [];
    private bool _proofPending;
    private TaskImage? _current = new();
    private TaskImage _image
    {
        get => _current ?? throw new InvalidOperationException("Task root requires reconciliation.");
        set => _current = value;
    }

    public void EnsureAvailable()
    {
        lock (_gate)
        {
            if (_proofPending)
                throw new InvalidOperationException("Task root requires reconciliation.");
            _ = _image;
        }
    }

    private void Commit(ThreadSnapshot? before = null, InputClaim? claim = null, Run? terminal = null,
        AgentMessage? final = null, AgentThread? create = null, PendingStops? stops = null,
        Guid? authorization = null, Guid? operation = null, TaskRunObservation? clearance = null,
        TaskRunObservation? recovery = null, System.Collections.Immutable.ImmutableArray<AgentMessage> pairs = default)
    {
        if (_store != null && _store.Held(Root.Id) && clearance == null)
            _image = _image with { Holds = _image.Holds.Union(_store.Load(Root.Id).Holds) };
        var next = _image with { Version = checked(_image.Version + 1), Sequence = checked((_store?.Sequence(Root.Id) ?? _image.Sequence) + 1) };
        if (terminal != null)
        {
            var owner = next.Owners[terminal.Id];
            next = next with { Owners = next.Owners.SetItem(terminal.Id, owner with { Revision = checked(before!.Thread.Revision + 1) }) };
        }
        var change = new TaskChange(Root.Id, _image.Version, next, before, claim, terminal, final, create)
        {
            Previous = _view?.Image,
            Authorization = authorization,
            Recovery = recovery,
            Clearance = clearance,
            Operation = operation ?? Guid.NewGuid(),
            InterruptedPairs = pairs.IsDefault ? [] : pairs
        };
        if (_persistent != null)
        {
            _proposal = change;
            _pendingStops = stops;
            _image = next;
            return;
        }
        try
        {
            if (!_store!.TryCommit(change, _signals))
                throw new InvalidOperationException("Stale task transition.");
            _image = next;
        }
        catch (Exception error)
        {
            var delivery = claim?.Run.DeliveryId ?? terminal?.DeliveryId;
            bool worker = delivery is Guid key && next.Nodes[next.Receipts[key].Delivery.TaskId].WorkerOwned;
            if (worker)
            {
                _dispatch!.Generation = null;
                _dispatch.Signal.Pulse();
            }

            // Never use the proposed image after a failed write. A failed
            // read must also wake parked hosts and fence the proposed lease,
            // which may never have made it as far as RunStarted.
            _current = null;
            _uncertainWrites[change.Operation] = change;
            try
            {
                _image = _store!.Load(Root.Id);
            }
            catch
            {
                _proofPending = true;
                if (worker)
                    _dispatch!.Quarantine((claim?.Run ?? terminal!).Id);
                _signals.Pulse();
                throw;
            }

            if (_store!.Committed(Root.Id, change.Operation))
            {
                stops?.Confirm();
                if (worker && terminal != null && Settled(terminal, before!, final, _image))
                    throw new SettledDeliveryException(terminal.Id, error);
            }
            if (worker && claim != null && _image.Receipts.ContainsKey(delivery!.Value))
                _dispatch!.Quarantine(claim.Run.Id);
            throw;
        }
        stops?.Confirm();
    }

    private bool Settled(Run run, ThreadSnapshot before, AgentMessage? final, TaskImage installed)
    {
        var receipt = installed.Receipts[run.DeliveryId!.Value];
        var current = Snapshot(run.ThreadId);
        if (receipt.RunId != run.Id || receipt.Status != run.Status || receipt.Failure != run.Failure ||
            current.Thread.ActiveRunId == run.Id || installed.Owners[run.Id].Revision != before.Thread.Revision + 1 ||
            !current.Runs.Contains(run) || run.Status == RunStatus.Interrupted ||
            final != null && !current.Messages.Any(m => m.Ordinal == final.Ordinal && m.RunId == run.Id &&
                m.CreatedUtc == final.CreatedUtc && m.Content.Cast<TextBlock>().Select(t => t.Text).SequenceEqual(final.Content.Cast<TextBlock>().Select(t => t.Text))))
            return false;
        var calls = current.Invocations.Where(i => i.RunId == run.Id).ToArray();
        return calls.Length == run.ToolCalls && calls.All(i =>
            i.Status is InvocationStatus.Succeeded or InvocationStatus.Rejected && i.Result != null);
    }

    private void Update(TaskLedger node) =>
        _image = _image with { Nodes = _image.Nodes.SetItem(node.Link.TaskId, node) };

    public AgentThread Root { get; }

    public LinkedTree(IDelegationTaskStore store, LinkedPolicy policy, string agentId, WorkerDispatch? dispatch, Guid? rootId = null)
    {
        _store = store as IAtomicTaskStore;
        _persistent = store as IPersistentTaskStore;
        _policy = policy;
        _dispatch = dispatch;
        _signals = new(dispatch);
        policy.CheckNames(policy.Registry.Get(agentId).Definition);
        Root = new(rootId ?? Guid.NewGuid(), agentId, 0, null);
    }

    private IEnumerable<TaskLedger> Children(Guid parent) =>
        _image.CreationOrder.Select(id => _image.Nodes[id]).Where(n => n.Link.ParentThreadId == parent && n.Reserved);

    private bool HasCapacity(Guid episode, int depth, int slots = 0, int creations = 0) =>
        depth < _policy.Limits.MaxDepth &&
        _image.Nodes.Values.Count(n => n.Reserved) + slots < _policy.Limits.MaxOpenTasks &&
        _image.Nodes.Values.Count(n => n.Episode == episode) + creations < _policy.Limits.MaxTasksPerEpisode;

    private bool Held => _queueChanging || _queueProof != null || !_image.Holds.IsEmpty || _store?.Held(Root.Id) == true;
    private bool CanReceive(TaskDelivery item) => _image.CanReceive(item, Snapshot(Root.Id));

    private TaskDelivery? First(Guid id) =>
        _image.Pending.Values.Where(d => d.ToThreadId == id && CanReceive(d)).MinBy(d => d.Position);

    public bool Contains(Guid key)
    {
        lock (_gate)
            return _current != null && (_image.Nodes.ContainsKey(key) || _image.Pending.ContainsKey(key) ||
                _image.Receipts.ContainsKey(key) || _image.Retired.Contains(key));
    }

    public LinkedState Read(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var state = _image.Read(Snapshot(Root.Id)).Tree;
            return Held ? state with { Eligible = [] } : state;
        }
    }

    // Admission, successful initial run authorization and terminal status are independent facts.
    public AgentDefinition RecordAuthorization(Guid deliveryId, LinkedTurn turn)
    {
        lock (_gate)
        {
            var receipt = _image.Receipts[deliveryId];
            if (receipt.RunId != turn.Claim.Run.Id || turn.Claim.Run.DeliveryId != deliveryId ||
                _active.GetValueOrDefault(receipt.Delivery.ToThreadId) != turn)
                throw new InvalidOperationException("Unowned delivery.");
            if (_image.Stops.Contains(receipt.RunId))
                throw new DispatchStoppedException();
            _image = _image with { Authorized = _image.Authorized.Add(deliveryId) };
            Commit(authorization: receipt.RunId);
            var item = _image.Receipts[deliveryId].Delivery;
            return item.Kind == DeliveryKind.Question
                ? Recipient(item.ToThreadId, turn.Episode, null, generation: turn.Generation)
                : turn.Agent;
        }
    }

    private DeliveryReceipt? QuestionReceipt(TaskLedger node) => node.Task.Status == WaitingForParent && node.Task.OpenQuestion is { } q
        ? _image.Receipts.Values.FirstOrDefault(r => r.Delivery.Kind == DeliveryKind.Question &&
            r.Delivery.TaskId == node.Link.TaskId && r.Delivery.QuestionId == q.QuestionId &&
            r.Delivery.ToThreadId == node.Link.ParentThreadId && _image.Authorized.Contains(r.Delivery.DeliveryId))
        : null;

    public LinkedTurn? Admit(AgentDefinition? agent, string? input, Guid? delivery, long revision,
        Guid? previousEpisode, QueueModes modes, bool atQueueCap, CancellationToken token, object? generation, bool readyOnly)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_proofPending || _reconciling || _dispatch?.Reconciling == true || Held)
            {
                if (generation != null || readyOnly || previousEpisode != null ||
                    delivery is Guid spent && (_image.Receipts.ContainsKey(spent) || _image.Retired.Contains(spent)))
                    return null;
                throw new InvalidOperationException("Admission requires reconciliation.");
            }
            TaskDelivery? item = null;
            if (delivery is Guid key)
            {
                if (_image.Receipts.ContainsKey(key) || _image.Retired.Contains(key))
                    return null;
                item = _image.Pending[key];
                if (generation != null)
                {
                    if (_dispatch?.Generation != generation || First(item.ToThreadId) != item)
                        return null;
                }
                if (_image.Nodes[item.TaskId].WorkerOwned != (generation != null))
                    throw new InvalidOperationException("Wrong delivery owner.");
                if (First(item.ToThreadId) != item)
                    throw new InvalidOperationException("Delivery is not eligible.");
            }
            var id = item?.ToThreadId ?? Root.Id;
            var before = Snapshot(id);
            var owner = _policy.Registry.Get(before.Thread.AgentId).Definition;
            var node = _image.Owner(id);
            var source = item == null ? null : _image.Nodes[item.TaskId];
            var episode = source?.Episode ?? previousEpisode ?? Guid.NewGuid();
            bool draining = item == null && input == null;
            // A host drain may already have claimed a continuation after
            // this enumeration observed the preceding run settle.
            if ((readyOnly || previousEpisode != null) && (_image.Paused || before.Thread.ActiveRunId != null ||
                before.PendingInputs.IsEmpty || before.Thread.Revision != revision))
                return null;
            if (item == null && (owner != agent || before.Thread.Revision != revision ||
                before.Thread.ActiveRunId != null || _image.Paused && !draining ||
                input != null && First(id) != null))
                throw new InvalidOperationException("Incompatible parent admission.");

            var history = Project(id, item);
            var currentGeneration = _dispatch?.Generation;
            var effective = Recipient(id, episode, item?.Kind, generation: currentGeneration);
            var data = item == null ? input : item.Kind == DeliveryKind.Start ? Brief(source!.Task.Brief) : Serialize(item);
            var run = data == null ? null : new Run(Guid.NewGuid(), id, data, RunStatus.Created) { DeliveryId = delivery };
            var claim = RunAdmission.Prepare(before, run, modes, owner.Limits);
            token.ThrowIfCancellationRequested();
            if (draining && _image.Paused)
            {
                _image = _image with { Paused = false };
                if (claim == null)
                    Commit(before);
            }
            if (claim == null)
                return null;
            if (id == Root.Id)
            {
                var released = _image.Attached.Where(t => t != item?.TaskId && _image.Nodes[t].Task.ContinueParent);
                _image = _image with { Attached = _image.Attached.Except(released) };
            }
            if (item != null)
            {
                _image = _image with
                {
                    Pending = _image.Pending.Remove(item.DeliveryId),
                    Requested = _image.Requested.Remove(item.DeliveryId),
                    Receipts = _image.Receipts.Add(item.DeliveryId, new(item, claim.Run.Id, RunStatus.Running, null)),
                    AdmissionOrder = _image.AdmissionOrder.Add(item.DeliveryId)
                };
                if (item.Kind == DeliveryKind.Result)
                    Update(source! with { Reserved = false });
                else if (id == Root.Id && !source!.WorkerOwned && source.Task.Outcome == null)
                    _image = _image with { Attached = _image.Attached.Add(item.TaskId) };
                if (node != null)
                    Update(node.Set(Running));
            }
            _image = _image with
            {
                Owners = _image.Owners.Add(claim.Run.Id,
                new(id, Guid.NewGuid(), episode, claim.Lease.Revision, atQueueCap))
            };
            Commit(before, claim);
            var turn = new LinkedTurn(this, before, claim, effective, history, episode, atQueueCap)
            { Generation = currentGeneration, WorkerOwned = generation != null, SourceTaskId = item?.TaskId };
            _active.Add(id, turn);
            return turn;
        }
    }

    // Use the same declarations for preflight and admission, accounting for the slot
    // released by a result and the creation charged by a proposed delegation.
    private AgentDefinition Recipient(Guid id, Guid episode, DeliveryKind? kind, int creations = 0,
        Guid? answered = null, object? generation = null, bool preflight = false)
    {
        var node = _image.Owner(id);
        var owner = _policy.Registry.Get(Snapshot(id).Thread.AgentId).Definition;
        return _policy.Configure(owner,
            HasCapacity(episode, node?.Depth ?? 0, creations - (kind == DeliveryKind.Result ? 1 : 0), creations),
            node != null && node.Questions < _policy.Limits.MaxQuestionsPerTask,
            preflight && kind == DeliveryKind.Question || Children(id).Any(c =>
                c.Link.TaskId != answered && QuestionReceipt(c) != null),
            call => ValidateControl(id, call), node == null && generation != null);
    }

    private string? Mandatory(Guid id, TaskDelivery? item, HashSet<Guid>? pinned = null,
        TaskBrief? proposed = null, Guid? answered = null)
    {
        List<string> required = [];
        if (_image.Owner(id) is { } node)
            required.Add(Assignment(node.Task.Brief));
        foreach (var child in Children(id))
        {
            var receipt = QuestionReceipt(child);
            if (child.Link.TaskId == answered || receipt == null)
                continue;
            pinned?.Add(receipt.RunId);
            required.Add(Assignment(child.Task.Brief));
            required.Add(Label(Serialize(receipt.Delivery)));
        }
        if (item is { Kind: not DeliveryKind.Start })
        {
            if (item.Kind == DeliveryKind.Answer)
            {
                // Before publication the question is open. Afterwards it is archived by ID.
                var question = _image.Answered.GetValueOrDefault(item.QuestionId!.Value)?.Question ?? _image.Nodes[item.TaskId].Task.OpenQuestion!;
                required.Add(Label(JsonSerializer.Serialize(question, ToolDescriptor.Json)));
            }
            else
                required.Add(Assignment(proposed ?? _image.Nodes[item.TaskId].Task.Brief));
            required.Add(Label(Serialize(item)));
        }
        return required.Count == 0 ? null : string.Join('\n', required);
    }

    private LinkedHistory Project(Guid id, TaskDelivery? item)
    {
        HashSet<Guid> pinned = [];
        var mandatory = Mandatory(id, item, pinned);
        var shared = _image.Owner(id)?.FrozenHistory ?? [];
        Dictionary<Guid, string> prior = [];
        foreach (var run in Snapshot(id).Runs)
            if (run.DeliveryId is Guid key && _image.Authorized.Contains(key) && !pinned.Contains(run.Id) &&
                _image.Receipts[key].Delivery.Kind != DeliveryKind.Start)
                prior.Add(run.Id, Label(run.Input));
        return new(mandatory, shared, prior);
    }

    // Called after strict descriptor binding, including on every rewritten argument set.
    private bool ValidateControl(Guid id, ToolCallBlock call)
    {
        lock (_gate)
        {
            var turn = _active[id];
            var node = _image.Owner(id);
            if (turn.Aborted)
                return false;
            if (call.Name is LinkedPolicy.Delegate or Detach)
            {
                if (call.Name == Detach && (node != null || turn.Generation == null || turn.Generation != _dispatch?.Generation))
                    return false;
                var input = _policy.ParseDelegate(turn.Agent.Id, call);
                var target = _policy.Registry.Get(input.TargetId).Definition;
                var depth = (node?.Depth ?? 0) + 1;
                var next = _policy.Configure(target, HasCapacity(turn.Episode, depth, slots: 1, creations: 1),
                    true, false, _ => false);
                InputQueue.Validate(Brief(input.Brief), target.Limits);
                var minimum = new TaskDelivery(default, default, id, long.MaxValue, DeliveryKind.Result, null,
                    null, new(Failed, null, RunFailure.Limit));
                return ModelHistory.Available(next, Assignment(input.Brief)) >= 0 &&
                    Fits(turn.Episode, minimum, input.Brief) &&
                    (!input.ContinueParent || Fits(turn.Episode,
                        new(default, default, id, _image.NextPosition + 1, DeliveryKind.ContinueParent, null, null, null), input.Brief));
            }
            if (call.Name == Ask && node != null)
            {
                var question = call.Arguments.Deserialize<AskInput>(ToolDescriptor.Json)!;
                ArgumentException.ThrowIfNullOrWhiteSpace(question.Text);
                var parent = node.Link.ParentThreadId;
                return node.Questions < _policy.Limits.MaxQuestionsPerTask &&
                    Fits(node.Episode, new(default, node.Link.TaskId, parent, _image.NextPosition, DeliveryKind.Question,
                        Guid.Empty, question.Text, null));
            }
            var reply = call.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!;
            ArgumentException.ThrowIfNullOrWhiteSpace(reply.Text);
            if (!CanAnswer(id, reply))
                return false;
            var child = _image.Nodes[reply.TaskId];
            return Fits(child.Episode, new(default, reply.TaskId, child.Link.ChildThreadId, _image.NextPosition,
                DeliveryKind.Answer, reply.QuestionId, reply.Text, null)) &&
                (!child.Task.ContinueParent || Fits(child.Episode,
                    new(default, reply.TaskId, id, _image.NextPosition + 1, DeliveryKind.ContinueParent, null, null, null),
                    answered: reply.TaskId));
        }
    }

    private bool CanAnswer(Guid id, AnswerInput input) =>
        _image.Nodes.TryGetValue(input.TaskId, out var child) && child.Link.ParentThreadId == id &&
        child.Task.OpenQuestion?.QuestionId == input.QuestionId && QuestionReceipt(child) != null;

    private bool Fits(Guid episode, TaskDelivery delivery, TaskBrief? proposed = null, Guid? answered = null)
    {
        var id = delivery.ToThreadId;
        var agent = Recipient(id, episode, delivery.Kind, proposed == null ? 0 : 1, answered, _dispatch?.Generation, preflight: true);
        var data = Serialize(delivery);
        return data.Length <= agent.Limits.MaxInputChars &&
            System.Text.Encoding.UTF8.GetByteCount(data) <= agent.Limits.MaxInputBytes &&
            ModelHistory.Available(agent, Mandatory(id, delivery, proposed: proposed, answered: answered)) >= 0;
    }
}
