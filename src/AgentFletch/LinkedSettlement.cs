using System.Text.Json;
using static AgentFletch.DelegationStatus;
using static AgentFletch.LinkedPolicy;

namespace AgentFletch;

internal sealed partial class LinkedTree
{
    private TaskDelivery Enqueue(TaskLedger node, DeliveryKind kind, Guid? question = null, string? text = null)
    {
        var target = kind is DeliveryKind.Start or DeliveryKind.Answer
            ? node.Link.ChildThreadId : node.Link.ParentThreadId;
        var item = new TaskDelivery(Guid.NewGuid(), node.Link.TaskId, target, _image.NextPosition, kind,
            question, text, kind == DeliveryKind.Result ? node.Task.Outcome : null);
        _image = _image with { Pending = _image.Pending.Add(item.DeliveryId, item), NextPosition = checked(_image.NextPosition + 1), Published = _image.Published.Add(item.DeliveryId, item) };
        return item;
    }

    private AgentThread? Publish(LinkedTurn turn, TaskLedger? parent, ToolCallBlock call)
    {
        var run = turn.Claim.Run;
        TaskLedger child;
        AgentThread? created = null;
        if (call.Name == Ask)
        {
            var input = call.Arguments.Deserialize<AskInput>(ToolDescriptor.Json)!;
            var question = new TaskQuestion(Guid.NewGuid(), input.Text);
            _image = _image with { Questions = _image.Questions.Add(question.QuestionId, (run.Id, call.CallId)) };
            Update(parent!.Set(WaitingForParent, question) with { Questions = parent.Questions + 1 });
            Enqueue(parent!, DeliveryKind.Question, question.QuestionId, question.Text);
            return null;
        }
        if (call.Name is LinkedPolicy.Delegate or Detach)
        {
            var input = _policy.ParseDelegate(turn.Agent.Id, call);
            var thread = new AgentThread(Guid.NewGuid(), input.TargetId, 0, null);
            var mode = call.Name == Detach ? DelegationMode.Detached : DelegationMode.Linked;
            var link = new TaskLink(Guid.NewGuid(), mode, Root.Id, parent?.Link.TaskId,
                run.ThreadId, run.Id, call.CallId, thread.Id, input.TargetId);
            var ordinals = LinkedHistory.Select(turn.Snapshot, input.HistoryExchanges);
            var messages = turn.Snapshot.Messages;
            child = new(new(link, input.ContinueParent, input.Brief, ordinals, Ready, null, null),
                turn.Episode, (parent?.Depth ?? 0) + 1, mode == DelegationMode.Detached || parent?.WorkerOwned == true,
                [.. ordinals.SelectMany(i => new[] { messages[checked((int)i)], messages[checked((int)i + 1)] })]);
            if (mode == DelegationMode.Detached)
                turn.DetachedTaskId = link.TaskId;
            created = thread;
            _image = _image with
            {
                Nodes = _image.Nodes.Add(link.TaskId, child),
                ByThread = _image.ByThread.Add(thread.Id, link.TaskId),
                CreationOrder = _image.CreationOrder.Add(link.TaskId)
            };
            Enqueue(child, DeliveryKind.Start);
        }
        else
        {
            var reply = call.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!;
            child = _image.Nodes[reply.TaskId];
            var answer = Enqueue(child, DeliveryKind.Answer, reply.QuestionId, reply.Text);
            var record = new AnswerRecord(child.Task.OpenQuestion!, QuestionReceipt(child)!.Delivery.DeliveryId,
                run.Id, call.CallId, answer);
            _image = _image with { Answered = _image.Answered.Add(reply.QuestionId, record) };
            Update(child.Set(Ready));
        }
        if (parent == null)
        {
            if (!child.WorkerOwned)
                _image = _image with { Attached = _image.Attached.Add(child.Link.TaskId) };
        }
        else
            Update(parent.Set(WaitingForChild));
        if (child.Task.ContinueParent)
            Enqueue(child, DeliveryKind.ContinueParent);
        return created;
    }

    public Run Finish(LinkedTurn turn, Run run, long revision, AgentMessage? final)
    {
        using var signals = new PendingStops();
        lock (_gate)
        {
            var id = run.ThreadId;
            var node = _image.Owner(id);
            var snapshot = Snapshot(id);
            if (_active[id] != turn || snapshot.Thread.ActiveRunId != run.Id || snapshot.Thread.Revision != revision)
                throw new InvalidOperationException("Lost linked lease.");
            turn.DetachedTaskId = null;
            if (turn.Aborted || _image.Stops.Contains(run.Id))
                run = run with { Status = RunStatus.Cancelled, Failure = null };
            if (run.Status == RunStatus.Completed && turn.Control is { } control)
            {
                var invocation = snapshot.Invocations[^1];
                if (invocation.RunId != run.Id || invocation.Call.Name != control.Name || invocation.Call.CallId != control.CallId ||
                    invocation.Call.Arguments.GetRawText() != control.Arguments.GetRawText() ||
                    invocation.Status != InvocationStatus.Succeeded)
                    throw new InvalidOperationException("Missing control checkpoint.");
                if (control.Name is LinkedPolicy.Delegate or Detach && !HasCapacity(turn.Episode, node?.Depth ?? 0))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
                if (control.Name == Detach && turn.Generation != _dispatch?.Generation)
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Rejected };
                if (control.Name == Answer && !CanAnswer(id, control.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Rejected };
                // Other threads can authorize questions while the source exits middleware.
                // Recheck only framework constraints here, never application policy.
                if (run.Status == RunStatus.Completed && !ValidateControl(id, control))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
            }
            bool outstanding = node != null && Children(id).Any();
            if (outstanding && run.Status == RunStatus.Completed && turn.Control == null &&
                Children(id).All(c => QuestionReceipt(c) != null) && !_image.Pending.Values.Any(d => d.ToThreadId == id))
                run = run with { Status = RunStatus.Failed, Failure = RunFailure.Rejected };
            AgentThread? created = null;
            _active.Remove(id);
            bool uncertain = snapshot.Invocations.Any(i => i.RunId == run.Id && i.Status == InvocationStatus.Uncertain);
            if (uncertain)
                _image = _image with { Holds = _image.Holds.Add(run.Id) };
            if (turn.WorkerOwned && (run.Status == RunStatus.Interrupted || uncertain))
                _dispatch!.Quarantine(run.Id);
            if (run.DeliveryId is Guid delivery)
            {
                var receipt = _image.Receipts[delivery] with { Status = run.Status, Failure = run.Failure };
                _image = _image with { Receipts = _image.Receipts.SetItem(delivery, receipt) };
            }
            if (node == null && (run.Status != RunStatus.Completed ||
                turn.AtQueueCap && !Snapshot(id).PendingInputs.IsEmpty))
                _image = _image with { Paused = true };
            if (run.Status == RunStatus.Completed && turn.Control != null)
                created = Publish(turn, node, turn.Control);
            else if (node == null)
            {
                if (run.Status == RunStatus.Cancelled)
                    Abort(signals);
            }
            else if (run.Status == RunStatus.Completed && outstanding)
                Update(node.Set(WaitingForChild));
            else
            {
                var outcome = run.Status switch
                {
                    _ when uncertain || run.Status == RunStatus.Interrupted => new TaskOutcome(Interrupted, null, null),
                    RunStatus.Completed => new(Completed, string.Concat(final!.Content.Cast<TextBlock>().Select(b => b.Text)), null),
                    RunStatus.Failed => new(Failed, null, run.Failure),
                    _ => new(Cancelled, null, null)
                };
                Close(node, outcome, signals, id);
            }
            Commit(snapshot, terminal: run, final: run.Status == RunStatus.Completed ? final : null, create: created, stops: signals);
        }
        return run;
    }

    // The caller token can outlive settlement. Never abort a successor run.
    public void CancelRun(LinkedTurn owner)
    {
        using var signals = new PendingStops();
        lock (_gate)
        {
            var id = owner.Claim.Run.ThreadId;
            if (_current == null || _active.GetValueOrDefault(id) != owner || owner.Aborted ||
                Snapshot(id).Thread.ActiveRunId != owner.Claim.Run.Id)
                return;
            if (id == Root.Id)
                Abort(signals);
            else
                Close(_image.Owner(id)!, new(Cancelled, null, null), signals);
            Commit(stops: signals);
        }
    }

    internal ValueTask<bool> AbortAsync(CancellationToken token)
    {
        // Keep the original admission boundary across sequence conflicts.
        // A successor can already have settled by the time we read again.
        Guid? last = null;
        System.Collections.Immutable.ImmutableHashSet<Guid>? attached = null;
        return DecideAsync(() =>
        {
            using var signals = new PendingStops();
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                var snapshot = Snapshot(Root.Id);
                var latest = snapshot.Runs.LastOrDefault()?.Id;
                if (attached == null)
                {
                    last = latest;
                    attached = _image.Attached;
                }
                if (latest != last || !_image.Attached.IsSubsetOf(attached))
                    return false;
                if (_image.Paused && _image.Attached.IsEmpty &&
                    (snapshot.Thread.ActiveRunId is not Guid active || _image.Stops.Contains(active)))
                    return false;
                Abort(signals);
                Commit(stops: signals);
            }
            return true;
        }, token);
    }

    public bool Cancel(Guid taskId, CancellationToken token, DelegationMode mode = DelegationMode.Linked)
    {
        using var signals = new PendingStops();
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var node = _image.Nodes[taskId];
            if (node.Link.Mode != mode)
                throw new InvalidOperationException("Wrong task mode.");
            if (node.Task.Outcome != null || node.Closing != null)
                return false;
            Close(node, new(Cancelled, null, null), signals);
            Commit(stops: signals);
        }
        return true;
    }

    // Stage local cancellation with the proposed image. Confirm under the
    // gate, then signal after leaving it, including on lost acknowledgement.
    private sealed class PendingStops : IDisposable
    {
        private readonly HashSet<LinkedTurn> _turns = [];
        private bool _confirmed;

        public void Add(LinkedTurn turn) => _turns.Add(turn);

        public void Confirm()
        {
            foreach (var turn in _turns)
                turn.Aborted = true;
            _confirmed = true;
        }

        public void Dispose()
        {
            if (!_confirmed)
                return;
            foreach (var turn in _turns)
            {
                try { turn.Stop.Cancel(); }
                catch (AggregateException) { } // Always signal the remaining children.
            }
        }
    }

    private void Abort(PendingStops signals)
    {
        _image = _image with { Paused = true };
        Stop(Root.Id, signals);
        foreach (var key in _image.Attached.ToArray())
            Close(_image.Nodes[key], new(Cancelled, null, null), signals);
        _image = _image with { Attached = [] };
    }

    private void Stop(Guid id, PendingStops signals)
    {
        if (Snapshot(id).Thread.ActiveRunId is Guid active)
            _image = _image with { Stops = _image.Stops.Add(active) };
        if (_active.TryGetValue(id, out var turn) && !turn.Aborted)
            signals.Add(turn);
    }

    // Close descendants before publishing their parent. Active tools keep their leases.
    // An outstanding result owns exactly one slot until its receipt or retirement.
    private void Close(TaskLedger node, TaskOutcome outcome, PendingStops signals, Guid? settling = null)
    {
        var stack = new Stack<TaskLedger>();
        stack.Push(node);
        while (stack.TryPop(out var current))
        {
            if (current.Task.Outcome != null)
                continue;
            var reason = current == node ? outcome : current.Closing ?? new(Cancelled, null, null);
            Update(current.Set(Cancelling) with { Closing = reason });
            _image = _image with { Attached = _image.Attached.Remove(current.Link.TaskId) };
            if (current.Link.ChildThreadId != settling)
                Stop(current.Link.ChildThreadId, signals);
            foreach (var item in _image.Pending.Values.Where(d => d.ToThreadId == current.Link.ChildThreadId ||
                d.TaskId == current.Link.TaskId && (d.Kind != DeliveryKind.ContinueParent || outcome.Status == Cancelled)).ToArray())
            {
                _image = _image with
                {
                    Pending = _image.Pending.Remove(item.DeliveryId),
                    Requested = _image.Requested.Remove(item.DeliveryId),
                    Retired = _image.Retired.Add(item.DeliveryId)
                };
                if (item.Kind == DeliveryKind.Result)
                    Update(_image.Nodes[item.TaskId] with { Reserved = false });
            }
            foreach (var child in Children(current.Link.ChildThreadId))
                stack.Push(child);
        }
        // Creation order is topological. A later settlement can also finish its waiting ancestors.
        foreach (var closing in _image.CreationOrder.Reverse().Select(id => _image.Nodes[id]).Where(n => n.Closing != null))
        {
            if (closing.Link.ChildThreadId != settling && Snapshot(closing.Link.ChildThreadId).Thread.ActiveRunId != null || Children(closing.Link.ChildThreadId).Any())
                continue;
            var parentId = closing.Link.ParentThreadId;
            var result = closing.Closing!;
            var notice = new TaskDelivery(default, closing.Link.TaskId, parentId, _image.NextPosition, DeliveryKind.Result,
                null, null, result);
            // Only success text can be discarded to fit. An uncertain effect remains
            // Interrupted even when the parent must reconcile a ContextLimit receipt.
            if (result.Status == Completed && !Fits(closing.Episode, notice))
                result = new(Failed, null, RunFailure.Limit);
            bool retire = _image.Owner(parentId)?.Closing != null;
            var settled = closing with
            {
                Task = closing.Task with { Status = result.Status, Outcome = result },
                Closing = null,
                Reserved = !retire
            };
            Update(settled);
            if (!retire)
                Enqueue(settled, DeliveryKind.Result);
        }
    }
}
