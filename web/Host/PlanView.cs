using AgentFletch;
using AgentFletch.Tools.Todo;
using static Plans;

internal sealed class PlanView(ThreadSnapshot root, TaskState state, ThreadSnapshot? child, bool detached, ReviewEdge? edge = null, CompletionStops? stops = null, string? localOwner = null)
{
    private LinkedState Tree => state.Tree;
    private LinkedTask? Assignment => Tree.Tasks.SingleOrDefault();
    public Guid? TaskId => Assignment?.Link.TaskId;
    public Guid? Active => root.Thread.ActiveRunId;
    private bool Busy => Active != null;
    private string Owner => detached ? Organizer : Parent;
    public TaskDelivery? Notice => detached ? Tree.Pending.SingleOrDefault(d => d.TaskId == TaskId &&
        d.ToThreadId == root.Thread.Id && d.Kind is DeliveryKind.Question or DeliveryKind.Result) : null;
    private bool Requested => Notice is { } item && state.RequestedWakes.Contains(item.DeliveryId);
    public string? WakeAction => Requested || Tree.Paused ? null : Notice?.Kind switch
    {
        DeliveryKind.Question when !state.Wake.Clarification => "question",
        DeliveryKind.Result when !state.Wake.Completion => "result",
        _ => null
    };
    private bool Running => Busy || child?.Thread.ActiveRunId != null || !Tree.Pending.IsEmpty;
    public bool Empty => root.Runs.IsEmpty;
    public string Snapshot => $"{state.Version}-{TaskId:N}-{Conversations.Snapshot(root)}-{(child == null ? "" : Conversations.Snapshot(child))}";
    public ThreadSnapshot? Abandoned => Busy ? root : child?.Thread.ActiveRunId != null ? child : null;

    public bool RequiresReview => Running || Tree.Paused || Interrupted;
    public bool CanSave => CanNote && Delivered && Assignment?.Status == DelegationStatus.Completed &&
        !Running && !root.Runs.Any(ReviewEdge.Consent);

    public Recovery Decision(IEnumerable<TaskRunObservation> holds)
    {
        if (edge != null)
            return holds.Any() || Abandoned != null || Interrupted || !detached && (Tree.Paused || Tree.Eligible.IsEmpty)
                ? new("Interrupted or held review. Inspect saved steps and reconcile uncertain effects. No work will replay.")
                : detached ? new("Resume to enable background work under the saved wake settings. Paused work stays paused.", "reopen")
                : new("An unclaimed delivery is pending. Resume the review to continue.", "reopen");
        var actors = holds.Select(h => h.ThreadId == root.Thread.Id ? Owner :
            h.ThreadId == child?.Thread.Id ? Child : throw new InvalidDataException()).Distinct().ToArray();
        if (Abandoned is { } journal)
        {
            var run = journal.Runs[^1];
            if (journal.Invocations.Where(c => c.RunId == run.Id).Any(c => Recovery.Unsafe(c) ||
                c.Call.Name is not ("delegate_task" or "detach_task" or "ask_parent" or "answer_child")))
                return Recovery.Held(journal.Thread.AgentId);
            var step = run.DeliveryId == null ? (run == root.Runs[0] ? "Assignment" : "Note") :
                Tree.Receipts.Single(r => r.RunId == run.Id).Delivery.Kind.ToString();
            var decision = Recovery.Claimed(journal.Thread.AgentId, step);
            return actors.Length == 0 ? decision : decision with
            {
                Detail = $"{decision.Detail} Unresolved effects for {string.Join(" and ", actors)} will remain held."
            };
        }
        if (actors.Length != 0)
            return Recovery.Held(string.Join(" and ", actors));
        if (Interrupted)
        {
            var spent = Tree.Receipts.FirstOrDefault(r => r.Status is not (RunStatus.Completed or RunStatus.Running) &&
                r.Delivery.Kind is DeliveryKind.Question or DeliveryKind.Result);
            return new($"{Owner} · {spent?.Delivery.Kind.ToString() ?? "Assignment"} was consumed without a reply. Start a new workshop. This one stays read-only.");
        }
        var next = Tree.Pending.IsEmpty ? "No outstanding deliveries." :
            "Pending work: " + string.Join(", ", Tree.Pending.Select(item => item.Kind.ToString())) + ".";
        return new(next + (CanDrain ? $" {Owner} will stay paused." : " Reopen to allow eligible work under the saved wake settings."), "reopen");
    }

    public bool Matches(TaskRunObservation observed) => Abandoned is { } journal &&
        observed.RootId == root.Thread.Id && observed.ThreadId == journal.Thread.Id &&
        observed.RunId == journal.Thread.ActiveRunId && observed.OwnerNonce != Guid.Empty &&
        observed.Status == RunStatus.Running && observed.Version == state.Version &&
        observed.DeliveryId == journal.Runs[^1].DeliveryId && observed.Revision == journal.Thread.Revision;

    public bool Interrupted => !Empty && !Busy && (Assignment == null ||
        Tree.Receipts.Any(r => r.Status is not (RunStatus.Completed or RunStatus.Running) &&
            (r.Delivery.Kind == DeliveryKind.Result ||
             r.Delivery.Kind == DeliveryKind.Question && Assignment.Outcome == null)));
    public bool CanDrain => (Tree.Paused || Queued != null) && !Busy;
    public bool CanCancel => Assignment is { Outcome: null, Status: not DelegationStatus.Cancelling };
    public bool CanAbort => !Tree.Paused && (detached
        ? Busy && root.Runs[^1].DeliveryId == null && root.Runs.Length > 1
        : Busy || CanCancel);
    public string? Queued => root.PendingInputs.SingleOrDefault()?.Text;
    private bool Available => !Tree.Paused && Queued == null &&
        (detached && Assignment != null || Assignment?.ContinueParent == true || Delivered);
    public bool CanNote => Available && !Busy && !Tree.Eligible.Any(d => d.ToThreadId == root.Thread.Id);
    public bool CanQueue => !detached && Available && Busy && root.Runs[^1].DeliveryId == null &&
        root.Runs[^1].Input.StartsWith(PlannerClient.Note, StringComparison.Ordinal);
    private bool Delivered => Tree.Receipts.Any(r => r.Delivery.Kind == DeliveryKind.Result && r.Status == RunStatus.Completed);

    public object Project(bool blocked, bool held, string snapshot, Recovery? recovery = null)
    {
        var steps = new List<ReviewStep>();
        var receipts = Tree.Receipts.ToDictionary(r => r.RunId);
        var runs = root.Runs.Concat(child?.Runs ?? []).ToDictionary(r => r.Id);
        var messages = root.Messages.ToLookup(m => m.RunId);
        var link = Assignment?.Link;
        if (link != null && (!Assignment!.SharedUserOrdinals.IsEmpty || link.ParentRunId != root.Runs[0].Id ||
            !Succeeded(root, link.ParentRunId, link.CallId, detached ? "detach_task" : "delegate_task")))
            throw new InvalidDataException();

        // A receipt alone means admission. Show a result only after checking
        // both sides of the clarification and the final Planner response.
        if (root.PendingInputs.Any(i => detached || i.Kind != QueuedInputKind.FollowUp ||
                !i.Text.StartsWith(PlannerClient.Follow, StringComparison.Ordinal)) ||
            child?.PendingInputs.IsEmpty == false ||
            runs.Values.Any(r => r.DeliveryId != null && !receipts.ContainsKey(r.Id)) ||
            child?.Runs.Any(r => r.DeliveryId == null) == true ||
            Tree.Pending.Any(item => item.TaskId != TaskId ||
                item.ToThreadId != (item.Kind is DeliveryKind.Start or DeliveryKind.Answer ? child : root)?.Thread.Id ||
                Tree.Receipts.Any(r => r.Delivery.DeliveryId == item.DeliveryId)))
            throw new InvalidDataException();
        foreach (var receipt in Tree.Receipts)
        {
            var item = receipt.Delivery;
            var target = item.Kind is DeliveryKind.Start or DeliveryKind.Answer ? child : root;
            if (link == null || target == null || item.TaskId != link.TaskId || item.ToThreadId != target.Thread.Id ||
                !runs.TryGetValue(receipt.RunId, out var run) || run.ThreadId != item.ToThreadId ||
                run.DeliveryId != item.DeliveryId || run.Status != receipt.Status)
                throw new InvalidDataException();
        }
        if (localOwner != null)
            return Local(snapshot, blocked);
        if (edge != null)
            return ProjectReview(edge, blocked, held, snapshot, recovery);
        foreach (var run in root.Runs)
        {
            if (run.DeliveryId == null)
            {
                var input = ((TextBlock)messages[run.Id].Single(m => m.Role == MessageRole.User).Content.Single()).Text;
                string? reply = null;
                if (run.Id != root.Runs[0].Id && run.Status == RunStatus.Completed)
                {
                    var prefix = input.StartsWith(PlannerClient.Note, StringComparison.Ordinal) ? PlannerClient.Note : PlannerClient.Follow;
                    reply = PlannerClient.Ack(input[prefix.Length..], detached);
                    CheckReply(messages[run.Id], reply);
                }
                if (detached && input.StartsWith(PlannerClient.Note, StringComparison.Ordinal))
                    input = input[PlannerClient.Note.Length..];
                steps.Add(new(Owner, run.Id == link?.ParentRunId ? "Assigned to Supplies" : run.Status.ToString(), input, reply));
                continue;
            }
            var delivery = receipts[run.Id].Delivery;
            if (delivery.Kind == DeliveryKind.ContinueParent)
                continue;
            if (delivery.Kind == DeliveryKind.Question)
            {
                var answered = run.Status == RunStatus.Completed && Succeeded(root, run.Id, null, "answer_child");
                steps.Add(new(Child, $"Asked {Owner} about spare packs", null, null));
                steps.Add(new(Owner, answered ? "Answered Supplies" : run.Status.ToString(), null, null));
            }
            if (delivery.Kind == DeliveryKind.Result)
            {
                string? result = null;
                if (run.Status == RunStatus.Completed && Assignment?.Status == DelegationStatus.Completed)
                {
                    var start = Tree.Receipts.Single(r => r.Delivery.Kind == DeliveryKind.Start);
                    var ask = Tree.Receipts.Single(r => r.Delivery.Kind == DeliveryKind.Question);
                    var answer = Tree.Receipts.Single(r => r.Delivery.Kind == DeliveryKind.Answer);
                    var count = int.Parse(root.Runs[0].Input.Split(' ')[2]);
                    if (start.Status != RunStatus.Completed || ask.Status != RunStatus.Completed ||
                        answer.Status != RunStatus.Completed || ask.Delivery.QuestionId == null ||
                        ask.Delivery.QuestionId != answer.Delivery.QuestionId || answer.Delivery.Text != "2" ||
                        !Succeeded(child!, start.RunId, null, "ask_parent") || !Succeeded(root, ask.RunId, null, "answer_child") ||
                        delivery.Outcome != Assignment.Outcome || delivery.Outcome?.Text != (count + 2).ToString())
                        throw new InvalidDataException();
                    result = PlannerClient.Report(count);
                    CheckReply(messages[run.Id], result);
                }
                steps.Add(new(Owner, result != null ? "Confirmed pack count" :
                    run.Status == RunStatus.Completed ? "Received outcome" : run.Status.ToString(), null, result));
            }
        }
        blocked |= Interrupted;
        var phase = blocked ? "Blocked" : CanDrain ? "Paused" : Running ? "Working" : "Ready";
        return new
        {
            snapshot,
            recovery,
            phase,
            owner = Owner,
            background = Background(blocked, held),
            steps,
            queued = Queued,
            canQueue = !blocked && CanQueue,
            taskId = TaskId,
            status = Assignment?.Status.ToString(),
            available = Assignment?.ContinueParent,
            delivered = Delivered,
            canNote = !blocked && CanNote,
            canCancel = !blocked && CanCancel,
            canAbort = !blocked && CanAbort,
            canDrain = !blocked && CanDrain,
            clearContinues = !blocked && CanDrain && !Tree.Paused
        };
    }

    private object? Background(bool blocked, bool held) => detached ? new
    {
        wake = blocked ? null : WakeAction,
        requested = Requested,
        question = state.Wake.Clarification,
        completion = state.Wake.Completion,
        held
    } : null;

    private object ProjectReview(ReviewEdge route, bool blocked, bool held, string snapshot, Recovery? recovery)
    {
        if (Assignment?.ContinueParent == true || Queued != null || root.Runs.Count(ReviewEdge.Consent) > 1 ||
            !detached && root.Runs.Count(r => r.DeliveryId == null) > 2 ||
            root.Invocations.Any(i => i.Call.Name == TodoTool.ToolName && !root.Runs.Skip(1).Any(r =>
                r.Id == i.RunId && ReviewEdge.Consent(r))) ||
            child?.Invocations.Any(i => !(route.Hybrid && ReviewStage.Auxiliary(i) && i.Call.Name != "list_agents") && !WorkspaceProfile.Reader(i.Call.Name) && i.Call.Name != "ask_parent") == true ||
            root.Invocations.Any(i => !(route.Hybrid && ReviewStage.Auxiliary(i)) && i.Call.Name != route.AssignmentTool && i.Call.Name is not ("answer_child" or TodoTool.ToolName)))
            throw new InvalidDataException();
        var steps = new List<ReviewStep>();
        var question = Tree.Receipts.SingleOrDefault(r => r.Delivery.Kind == DeliveryKind.Question);
        var answer = Tree.Receipts.SingleOrDefault(r => r.Delivery.Kind == DeliveryKind.Answer);
        if (question != null && (child == null || !child.Invocations.Any(i => i.Call.Name == "ask_parent" &&
            i.Status == InvocationStatus.Succeeded && Tree.Receipts.Any(r =>
                r.Delivery.Kind == DeliveryKind.Start && r.RunId == i.RunId && r.Status == RunStatus.Completed))))
            throw new InvalidDataException();
        if (answer != null && (question?.Delivery.QuestionId == null ||
            question.Delivery.QuestionId != answer.Delivery.QuestionId ||
            !Succeeded(root, question.RunId, null, "answer_child")))
            throw new InvalidDataException();
        foreach (var run in root.Runs)
        {
            var delivery = Tree.Receipts.SingleOrDefault(r => r.RunId == run.Id)?.Delivery;
            if (delivery?.Kind == DeliveryKind.Question)
            {
                steps.Add(new(route.Child, $"Asked {route.Parent} for clarification", null, null));
                steps.Add(new(route.Parent, answer != null ? $"Answered {route.Child}" : run.Status.ToString(), null, null,
                    stops?.Matches(run) == true, stops?.ToolAdvice(run)));
                continue;
            }
            if (delivery != null && (delivery.Kind != DeliveryKind.Result || delivery.Outcome != Assignment?.Outcome))
                throw new InvalidDataException();
            string? report = null;
            var note = detached && delivery == null && run != root.Runs[0] && !ReviewEdge.Consent(run);
            if (run.Status == RunStatus.Completed && (note || delivery != null && Assignment?.Status == DelegationStatus.Completed))
            {
                var last = root.Messages.Last(m => m.RunId == run.Id);
                if (last.Role != MessageRole.Assistant || last.Content is not [TextBlock text]) throw new InvalidDataException();
                report = text.Text;
            }
            steps.Add(new(route.Parent, run.Id == Assignment?.Link.ParentRunId ? $"Assigned to {route.Child}" :
                report != null ? note ? "Replied" : "Received findings" : run.Status.ToString(), delivery == null ? run.Input : null, report,
                stops?.Matches(run) == true, stops?.ToolAdvice(run)));
        }
        // Receipts have already been bound to this assignment, destination and run.
        if (child?.Runs.LastOrDefault() is { } failed && stops?.ToolAdvice(failed) is { } advice &&
            Tree.Receipts.Any(r => r.RunId == failed.Id && r.Delivery.ToThreadId == child.Thread.Id))
            steps.Add(new(route.Child, "Failed", null, null, ToolAdvice: advice));
        blocked |= Interrupted || !detached && Tree.Paused;
        return new
        {
            snapshot,
            recovery,
            owner = route.Parent,
            reviewer = route.Child,
            steps,
            taskId = TaskId,
            status = Assignment?.Status.ToString(),
            delivered = Delivered,
            phase = blocked ? "Blocked" : CanDrain ? "Paused" : Running ? "Working" : "Ready",
            canCancel = !blocked && CanCancel,
            background = Background(blocked, held),
            canAbort = !blocked && detached && CanAbort,
            canDrain = !blocked && detached && CanDrain,
            canNote = !blocked && (detached ? CanNote : CanSave),
            canSave = !blocked && CanSave,
            checklist = TodoTool.Read(root)
        };
    }

    private object Local(string snapshot, bool retired)
    {
        var initial = root.Runs.FirstOrDefault();
        if (root.Runs.Length > 2 || child?.Runs.Length > 1 ||
            initial != null && !initial.Input.StartsWith(OwnerLink.Input, StringComparison.Ordinal) ||
            Assignment != null && (Assignment.Brief.RelevantContext != initial!.Input[OwnerLink.Input.Length..] ||
                !root.Invocations.Any(i => i.RunId == initial.Id && i.Call.Name == "load_skill" && i.Status == InvocationStatus.Succeeded)))
            throw new InvalidDataException();
        var start = Tree.Receipts.SingleOrDefault(r => r.Delivery.Kind == DeliveryKind.Start);
        var result = Tree.Receipts.SingleOrDefault(r => r.Delivery.Kind == DeliveryKind.Result);
        var steps = new List<ReviewStep>();
        if (initial != null)
            steps.Add(new(localOwner!, Assignment == null ? initial.Status.ToString() : "Assigned via delegation-v1",
                initial.Input[OwnerLink.Input.Length..], null));
        if (start != null)
            steps.Add(new(OwnerLink.Target, start.Status.ToString(), null, null));
        string? report = null;
        if (Delivered && Assignment?.Outcome is { Status: DelegationStatus.Completed, Text: { } text })
        {
            if (start?.Status != RunStatus.Completed || result?.Delivery.Outcome != Assignment.Outcome)
                throw new InvalidDataException();
            CheckReply(child!.Messages.Where(m => m.RunId == start.RunId), text);
            CheckReply(root.Messages.Where(m => m.RunId == result.RunId), text);
            report = text;
        }
        if (result != null)
            steps.Add(new(localOwner!, report == null ? "No confirmed result" : "Received outline", null, report));
        return new
        {
            snapshot,
            owner = localOwner,
            local = true,
            retired,
            steps,
            taskId = TaskId,
            childThread = child?.Thread.Id,
            parentRun = initial?.Id,
            childRun = start?.RunId,
            resultRun = result?.RunId,
            delivered = report != null,
            status = Assignment?.Status.ToString(),
            canStart = Empty && !retired,
            phase = retired ? "Read only" : Interrupted ? "Blocked" : Running ? "Working" : "Ready"
        };
    }

    private bool Succeeded(ThreadSnapshot journal, Guid run, string? call, string name) =>
        journal.Invocations.SingleOrDefault(i => i.RunId == run && !((edge?.Hybrid == true || localOwner != null) && ReviewStage.Auxiliary(i))) is { Status: InvocationStatus.Succeeded } item &&
        item.Call.Name == name && (call == null || item.Call.CallId == call);

    private static void CheckReply(IEnumerable<AgentMessage> messages, string expected)
    {
        if (messages.Last() is not { Role: MessageRole.Assistant } reply ||
            reply.Content.Single() is not TextBlock text || text.Text != expected)
            throw new InvalidDataException();
    }
}
