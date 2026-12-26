using System.Text.Json;
using static AgentFletch.DelegationStatus;
using static AgentFletch.LinkedPolicy;

namespace AgentFletch;

internal sealed partial class LinkedTree
{
    private void Enqueue(Node node, DeliveryKind kind, Guid? question = null, string? text = null)
    {
        var target = kind is DeliveryKind.Start or DeliveryKind.Answer
            ? node.Link.ChildThreadId : node.Link.ParentThreadId;
        var item = new TaskDelivery(Guid.NewGuid(), node.Link.TaskId, target, _position++, kind,
            question, text, kind == DeliveryKind.Result ? node.Task.Outcome : null);
        _pending.Add(item.DeliveryId, item);
    }

    private void Publish(LinkedTurn turn, Node? parent, ToolCallBlock call)
    {
        var run = turn.Claim.Run;
        Node child;
        if (call.Name == Ask)
        {
            var input = call.Arguments.Deserialize<AskInput>(ToolDescriptor.Json)!;
            var question = new TaskQuestion(Guid.NewGuid(), input.Text);
            parent!.Questions++;
            parent.Set(WaitingForParent, question);
            Enqueue(parent, DeliveryKind.Question, question.QuestionId, question.Text);
            return;
        }
        if (call.Name == LinkedPolicy.Delegate)
        {
            var input = _policy.ParseDelegate(turn.Agent.Id, call);
            var thread = new AgentThread(Guid.NewGuid(), input.TargetId, 0, null);
            var link = new TaskLink(Guid.NewGuid(), DelegationMode.Linked, Root.Id, parent?.Link.TaskId,
                run.ThreadId, run.Id, call.CallId, thread.Id, input.TargetId);
            child = new(new(link, input.ContinueParent, input.Brief,
                LinkedHistory.Select(turn.Snapshot, input.HistoryExchanges), Ready, null, null),
                turn.Episode, (parent?.Depth ?? 0) + 1);
            _store.Add(thread, Root.Id, _gate);
            _nodes.Add(link.TaskId, child);
            _byThread.Add(thread.Id, child);
            Enqueue(child, DeliveryKind.Start);
        }
        else
        {
            var reply = call.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!;
            child = _nodes[reply.TaskId];
            _answered.Add(reply.QuestionId, child.Task.OpenQuestion!);
            child.Set(Ready);
            Enqueue(child, DeliveryKind.Answer, reply.QuestionId, reply.Text);
        }
        if (parent == null)
            _attached.Add(child.Link.TaskId);
        else
            parent.Set(WaitingForChild);
        if (child.Task.ContinueParent)
            Enqueue(child, DeliveryKind.ContinueParent);
    }

    public Run Finish(LinkedTurn turn, Run run, long revision, AgentMessage? final)
    {
        List<CancellationTokenSource> signals = [];
        lock (_gate)
        {
            var id = run.ThreadId;
            var node = _byThread.GetValueOrDefault(id);
            var snapshot = _store.Snapshot(id);
            if (_active[id] != turn || snapshot.Thread.ActiveRunId != run.Id || snapshot.Thread.Revision != revision)
                throw new InvalidOperationException("Lost linked lease.");
            if (turn.Aborted)
                run = run with { Status = RunStatus.Cancelled, Failure = null };
            if (run.Status == RunStatus.Completed && turn.Control is { } control)
            {
                var invocation = snapshot.Invocations[^1];
                if (invocation.RunId != run.Id || invocation.Call != control ||
                    invocation.Status != InvocationStatus.Succeeded)
                    throw new InvalidOperationException("Missing control checkpoint.");
                if (control.Name == LinkedPolicy.Delegate && !HasCapacity(turn.Episode, node?.Depth ?? 0))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
                if (control.Name == Answer && !CanAnswer(id, control.Arguments.Deserialize<AnswerInput>(ToolDescriptor.Json)!))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Rejected };
                // Other threads can authorize questions while the source exits middleware.
                // Recheck only framework constraints here, never application policy.
                if (run.Status == RunStatus.Completed && !ValidateControl(id, control))
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
            }
            bool outstanding = node != null && Children(id).Any();
            if (outstanding && run.Status == RunStatus.Completed && turn.Control == null &&
                Children(id).All(c => QuestionReceipt(c) != null) && !_pending.Values.Any(d => d.ToThreadId == id))
                run = run with { Status = RunStatus.Failed, Failure = RunFailure.Rejected };
            _store.Finish(run, revision, run.Status == RunStatus.Completed ? final : null);
            _active.Remove(id);
            if (run.DeliveryId is Guid delivery)
                _receipts[delivery] = _receipts[delivery] with { Status = run.Status, Failure = run.Failure };
            if (node == null && (run.Status != RunStatus.Completed ||
                turn.AtQueueCap && !_store.Snapshot(id).PendingInputs.IsEmpty))
                _paused = true;
            if (run.Status == RunStatus.Completed && turn.Control != null)
                Publish(turn, node, turn.Control);
            else if (node == null)
            {
                if (run.Status == RunStatus.Cancelled)
                    Abort(signals);
            }
            else if (run.Status == RunStatus.Completed && outstanding)
                node.Set(WaitingForChild);
            else
            {
                var uncertain = snapshot.Invocations.Any(i => i.RunId == run.Id && i.Status == InvocationStatus.Uncertain);
                var outcome = run.Status switch
                {
                    _ when uncertain || run.Status == RunStatus.Interrupted => new TaskOutcome(Interrupted, null, null),
                    RunStatus.Completed => new(Completed, string.Concat(final!.Content.Cast<TextBlock>().Select(b => b.Text)), null),
                    RunStatus.Failed => new(Failed, null, run.Failure),
                    _ => new(Cancelled, null, null)
                };
                Close(node, outcome, signals);
            }
        }
        Signal(signals);
        return run;
    }

    // The caller token can outlive settlement. Never abort a successor run.
    public void CancelRun(LinkedTurn owner)
    {
        List<CancellationTokenSource> signals = [];
        lock (_gate)
        {
            var id = owner.Claim.Run.ThreadId;
            if (_active.GetValueOrDefault(id) != owner || owner.Aborted)
                return;
            if (id == Root.Id)
                Abort(signals);
            else
                Close(_byThread[id], new(Cancelled, null, null), signals);
        }
        Signal(signals);
    }

    public bool Cancel(Guid? taskId, CancellationToken token)
    {
        List<CancellationTokenSource> signals = [];
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (taskId is Guid key)
            {
                var node = _nodes[key];
                if (node.Task.Outcome != null || node.Closing != null)
                    return false;
                Close(node, new(Cancelled, null, null), signals);
            }
            else
            {
                if (_paused && !_attached.Any() && (!_active.TryGetValue(Root.Id, out var active) || active.Aborted))
                    return false;
                Abort(signals);
            }
        }
        Signal(signals);
        return true;
    }

    private static void Signal(List<CancellationTokenSource> signals)
    {
        foreach (var source in signals)
        {
            // Propagate to the active run before acknowledging the request. A
            // throwing callback cannot prevent cancellation of the next child.
            try { source.Cancel(); }
            catch (AggregateException) { }
        }
    }

    private void Abort(List<CancellationTokenSource> signals)
    {
        _paused = true;
        Stop(Root.Id, signals);
        foreach (var key in _attached.ToArray())
            Close(_nodes[key], new(Cancelled, null, null), signals);
        _attached.Clear();
    }

    private void Stop(Guid id, List<CancellationTokenSource> signals)
    {
        if (_active.TryGetValue(id, out var turn) && !turn.Aborted)
        {
            turn.Aborted = true;
            signals.Add(turn.Stop);
        }
    }

    // Close descendants before publishing their parent. Active tools keep their leases.
    // An outstanding result owns exactly one slot until its receipt or retirement.
    private void Close(Node node, TaskOutcome outcome, List<CancellationTokenSource> signals)
    {
        var stack = new Stack<Node>();
        stack.Push(node);
        while (stack.TryPop(out var current))
        {
            if (current.Task.Outcome != null)
                continue;
            current.Closing ??= new(Cancelled, null, null);
            if (current == node)
                current.Closing = outcome;
            current.Set(Cancelling);
            _attached.Remove(current.Link.TaskId);
            Stop(current.Link.ChildThreadId, signals);
            foreach (var item in _pending.Values.Where(d => d.ToThreadId == current.Link.ChildThreadId ||
                d.TaskId == current.Link.TaskId && (d.Kind != DeliveryKind.ContinueParent || outcome.Status == Cancelled)).ToArray())
            {
                _pending.Remove(item.DeliveryId);
                _retired.Add(item.DeliveryId);
                if (item.Kind == DeliveryKind.Result)
                    _nodes[item.TaskId].Reserved = false;
            }
            foreach (var child in Children(current.Link.ChildThreadId))
                stack.Push(child);
        }
        // Creation order is topological. A later settlement can also finish its waiting ancestors.
        foreach (var closing in _nodes.Values.Reverse().Where(n => n.Closing != null))
        {
            if (_active.ContainsKey(closing.Link.ChildThreadId) || Children(closing.Link.ChildThreadId).Any())
                continue;
            var parentId = closing.Link.ParentThreadId;
            var result = closing.Closing!;
            var notice = new TaskDelivery(default, closing.Link.TaskId, parentId, _position, DeliveryKind.Result,
                null, null, result);
            // Only success text can be discarded to fit. An uncertain effect remains
            // Interrupted even when the parent must reconcile a ContextLimit receipt.
            if (result.Status == Completed && !Fits(closing.Episode, notice))
                result = new(Failed, null, RunFailure.Limit);
            closing.Task = closing.Task with { Status = result.Status, Outcome = result };
            closing.Closing = null;
            if (_byThread.TryGetValue(parentId, out var recipient) && recipient.Closing != null)
                closing.Reserved = false;
            else
                Enqueue(closing, DeliveryKind.Result);
        }
    }
}
