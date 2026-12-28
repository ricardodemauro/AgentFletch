using AgentFletch;
using static Plans;

internal sealed class PlanView(ThreadSnapshot root, TaskState state, ThreadSnapshot? child)
{
    private LinkedState Tree => state.Tree;
    private LinkedTask? Assignment => Tree.Tasks.SingleOrDefault();
    public Guid? TaskId => Assignment?.Link.TaskId;
    private bool Busy => root.Thread.ActiveRunId != null;
    private bool Running => Busy || child?.Thread.ActiveRunId != null || !Tree.Pending.IsEmpty;
    public bool Empty => root.Runs.IsEmpty;
    public string Snapshot => $"{state.Version}-{Conversations.Snapshot(root)}";
    public bool Interrupted => !Empty && !Busy && (Assignment == null ||
        Assignment.Status == DelegationStatus.Interrupted ||
        Tree.Receipts.Any(r => r.Status is not (RunStatus.Completed or RunStatus.Running) &&
            (r.Delivery.Kind == DeliveryKind.Result ||
             r.Delivery.Kind == DeliveryKind.Question && Assignment.Outcome == null)));
    public bool CanDrain => Tree.Paused && !Busy;
    public bool CanCancel => Assignment is { Outcome: null, Status: not DelegationStatus.Cancelling };
    public bool CanAbort => !Tree.Paused && (Busy || CanCancel);
    public string? Queued => root.PendingInputs.SingleOrDefault()?.Text;
    private bool Available => !Tree.Paused && Queued == null &&
        (Assignment?.ContinueParent == true || Delivered);
    public bool CanNote => Available && !Busy && !Tree.Eligible.Any(d => d.ToThreadId == root.Thread.Id);
    public bool CanQueue => Available && Busy && root.Runs[^1].DeliveryId == null &&
        root.Runs[^1].Input.StartsWith(PlannerClient.Note, StringComparison.Ordinal);
    private bool Delivered => Tree.Receipts.Any(r => r.Delivery.Kind == DeliveryKind.Result && r.Status == RunStatus.Completed);

    public object Project(bool blocked)
    {
        var steps = new List<ReviewStep>();
        var receipts = Tree.Receipts.ToDictionary(r => r.RunId);
        var runs = root.Runs.Concat(child?.Runs ?? []).ToDictionary(r => r.Id);
        var messages = root.Messages.ToLookup(m => m.RunId);
        var link = Assignment?.Link;
        if (link != null && (!Assignment!.SharedUserOrdinals.IsEmpty || link.ParentRunId != root.Runs[0].Id ||
            !Succeeded(root, link.ParentRunId, link.CallId, "delegate_task")))
            throw new InvalidDataException();

        // A receipt alone means admission. Show a result only after checking
        // both sides of the clarification and the final Planner response.
        foreach (var receipt in Tree.Receipts)
        {
            var item = receipt.Delivery;
            var target = item.Kind is DeliveryKind.Start or DeliveryKind.Answer ? child : root;
            if (link == null || target == null || item.TaskId != link.TaskId || item.ToThreadId != target.Thread.Id ||
                !runs.TryGetValue(receipt.RunId, out var run) || run.ThreadId != item.ToThreadId ||
                run.DeliveryId != item.DeliveryId || run.Status != receipt.Status)
                throw new InvalidDataException();
        }
        foreach (var run in root.Runs)
        {
            if (run.DeliveryId == null)
            {
                var input = ((TextBlock)messages[run.Id].Single(m => m.Role == MessageRole.User).Content.Single()).Text;
                string? reply = null;
                if (run.Id != root.Runs[0].Id && run.Status == RunStatus.Completed)
                {
                    var prefix = input.StartsWith(PlannerClient.Note, StringComparison.Ordinal) ? PlannerClient.Note : PlannerClient.Follow;
                    reply = PlannerClient.Ack(input[prefix.Length..]);
                    CheckReply(messages[run.Id], reply);
                }
                steps.Add(new(Parent, run.Id == link?.ParentRunId ? "Assigned to Supplies" : run.Status.ToString(), input, reply));
                continue;
            }
            var delivery = receipts[run.Id].Delivery;
            if (delivery.Kind == DeliveryKind.ContinueParent)
                continue;
            if (delivery.Kind == DeliveryKind.Question)
            {
                var answered = run.Status == RunStatus.Completed && Succeeded(root, run.Id, null, "answer_child");
                steps.Add(new(Child, "Asked Planner about spare packs", null, null));
                steps.Add(new(Parent, answered ? "Answered Supplies" : run.Status.ToString(), null, null));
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
                steps.Add(new(Parent, result != null ? "Confirmed pack count" :
                    run.Status == RunStatus.Completed ? "Received outcome" : run.Status.ToString(), null, result));
            }
        }
        blocked |= Interrupted;
        var phase = blocked ? "Blocked" : CanDrain ? "Paused" : Running ? "Working" : "Ready";
        return new
        {
            snapshot = Snapshot,
            phase,
            owner = Parent,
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
            canDrain = !blocked && CanDrain
        };
    }

    private static bool Succeeded(ThreadSnapshot journal, Guid run, string? call, string name) =>
        journal.Invocations.SingleOrDefault(i => i.RunId == run) is { Status: InvocationStatus.Succeeded } item &&
        item.Call.Name == name && (call == null || item.Call.CallId == call);

    private static void CheckReply(IEnumerable<AgentMessage> messages, string expected)
    {
        if (messages.Last() is not { Role: MessageRole.Assistant } reply ||
            reply.Content.Single() is not TextBlock text || text.Text != expected)
            throw new InvalidDataException();
    }
}
