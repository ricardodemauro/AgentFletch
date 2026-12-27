using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Storage.Sqlite;

// Local operator boundary. Never pass this object to the read-only display.
internal sealed class Inspection(SqliteAgentStore store, AgentRunner runner, Guid root,
    string directory, AgentDefinition reviewer)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // The private session owner can manage its detached tasks. The optional
    // viewer is deliberately restricted to the first assignment only.
    public async Task<TaskLink?> Grant(Guid id)
    {
        var first = (await store.ReadTasksAsync(root)).Tree.Tasks.FirstOrDefault()?.Link;
        return first?.RootThreadId == root && first.TaskId == id ? first : null;
    }

    public async Task<bool> CanCancel(Guid id) =>
        (await store.ReadTasksAsync(root)).Tree.Tasks.Any(t => t.Link.RootThreadId == root &&
            t.Link.TaskId == id && t.Link.Mode == DelegationMode.Detached);

    public async Task<bool> CanResume() =>
        (await store.ReadTasksAsync(root)).Tree.Paused &&
        (await store.ReadAsync(root, default)).Thread.ActiveRunId == null &&
        (await runner.InspectTaskEffectHoldsAsync(root)).IsEmpty;

    public async Task<bool> CanAbort()
    {
        var tree = (await store.ReadTasksAsync(root)).Tree;
        return !tree.Paused && ((await store.ReadAsync(root, default)).Thread.ActiveRunId != null ||
            tree.Tasks.Any(t => t.Link.Mode == DelegationMode.Linked && t.Outcome == null) ||
            tree.Pending.Any(d => d.ToThreadId == root));
    }

    public async Task<bool> CanPrompt(string text)
    {
        var parent = await store.ReadAsync(root, default);
        var state = await store.ReadTasksAsync(root);
        if (parent.Thread.ActiveRunId != null || state.Tree.Paused ||
            state.Tree.Eligible.Any(d => d.ToThreadId == root) || !parent.PendingInputs.IsEmpty)
            return false;
        return text != "Lima" || state.Tree.Receipts.Any(r =>
            r.Delivery.Kind == DeliveryKind.Question && r.Status == RunStatus.Completed &&
            state.AuthorizedDeliveries.Contains(r.Delivery.DeliveryId) &&
            state.Tree.Tasks.Any(t => t.OpenQuestion?.QuestionId == r.Delivery.QuestionId));
    }

    public async Task<bool> CanWake(Guid id)
    {
        var tree = (await store.ReadTasksAsync(root)).Tree;
        return tree.Pending.Concat(tree.Receipts.Select(r => r.Delivery)).Any(d =>
            d.DeliveryId == id && d.ToThreadId == root && d.Kind is DeliveryKind.Question or DeliveryKind.Result &&
            tree.Tasks.Any(t => t.Link.TaskId == d.TaskId && t.Link.Mode == DelegationMode.Detached));
    }

    public static async Task Display(ITaskObservation view) =>
        Console.WriteLine("View " + JsonSerializer.Serialize(await view.ReadAsync(), Json));

    public async Task Show(bool audit)
    {
        var state = await store.ReadTasksAsync(root);
        var parent = await store.ReadAsync(root, default);
        if (!audit)
        {
            foreach (var task in state.Tree.Tasks)
                Console.WriteLine($"Task {task.Link.TaskId} {task.Status} {task.Outcome?.Text}");
            foreach (var item in state.Tree.Pending.Where(d => d.ToThreadId == root))
                Console.WriteLine($"Pending {item.Kind} {item.DeliveryId}");
            foreach (var message in parent.Messages.Where(m => m.Role == MessageRole.Assistant))
                foreach (var block in message.Content.OfType<TextBlock>())
                    Console.WriteLine($"Lead {block.Text}");
            return;
        }
        List<ThreadSnapshot> snapshots = [parent];
        foreach (var task in state.Tree.Tasks)
            snapshots.Add(await store.ReadAsync(task.Link.ChildThreadId, default));
        Console.WriteLine("Audit " + JsonSerializer.Serialize(new
        {
            state.Tree,
            state.RequestedWakes,
            Holds = (await runner.InspectTaskEffectHoldsAsync(root)).Length,
            Threads = snapshots.Select(s => new
            {
                s.Thread.Id,
                s.Thread.ActiveRunId,
                Users = s.Messages.Count(m => m.Role == MessageRole.User),
                Replies = s.Messages.Where(m => m.Role == MessageRole.Assistant)
                    .SelectMany(m => m.Content.OfType<TextBlock>().Select(b => new { m.RunId, b.Text })),
                Runs = s.Runs.Select(r => new { r.Id, r.Status, r.DeliveryId }),
                Calls = s.Invocations.Select(i => new { i.RunId, i.Call.Name, i.Call.CallId, i.Status })
            })
        }, Json));
    }

    public async Task<bool> Blocked()
    {
        var state = await store.ReadTasksAsync(root);
        bool blocked = !(await runner.InspectTaskEffectHoldsAsync(root)).IsEmpty;
        foreach (var thread in state.Tree.Tasks.Select(t => t.Link.ChildThreadId).Prepend(root))
            blocked |= (await store.ReadAsync(thread, default)).Thread.ActiveRunId != null;
        return blocked;
    }

    // Explicit operator attestation after process exit. Only the single
    // synthetic backlog result can be interrupted here. Never replay it.
    public async Task<bool> RecoverWake(Guid run)
    {
        var state = await store.ReadTasksAsync(root);
        var parent = await store.ReadAsync(root, default);
        if (parent.Thread.ActiveRunId != run || !parent.PendingInputs.IsEmpty ||
            state.Tree.Tasks is not [var task] || task.Brief.Objective != "backlog" ||
            task.Link.Mode != DelegationMode.Detached || task.Link.ParentThreadId != root ||
            task.Status != DelegationStatus.Completed || !state.Tree.Pending.IsEmpty ||
            !(await runner.InspectTaskEffectHoldsAsync(root)).IsEmpty)
            return false;

        var child = await store.ReadAsync(task.Link.ChildThreadId, default);
        var observation = await runner.InspectTaskRunAsync(root, root);
        if (child.Thread.ActiveRunId != null || child.Invocations is not [var lookup] ||
            lookup.Call.Name != "lookup" || lookup.Status != InvocationStatus.Succeeded ||
            observation.RunId != run || !observation.Invocations.IsEmpty ||
            observation.DeliveryId is not Guid id || !state.AuthorizedDeliveries.Contains(id) ||
            !state.Tree.Receipts.Any(r => r.RunId == run && r.Status == RunStatus.Running &&
                r.Delivery.DeliveryId == id && r.Delivery.Kind == DeliveryKind.Result &&
                r.Delivery.TaskId == task.Link.TaskId && r.Delivery.ToThreadId == root &&
                r.Delivery.Outcome == task.Outcome))
            return false;
        var path = Path.Combine(directory, $"lookup-{child.Thread.Id}");
        if (!File.Exists(path) || File.ReadAllText(path) != lookup.Call.CallId + "\n")
            return false;
        await ApplyDecision("recover-wake", observation);
        return true;
    }

    public async Task<bool> CanReconcile(string action)
    {
        var tasks = (await store.ReadTasksAsync(root)).Tree.Tasks;
        if (tasks.Length != 1 || tasks[0].Brief.Objective != "marker")
            return false;
        var child = await store.ReadAsync(tasks[0].Link.ChildThreadId, default);
        return action == "recover" ? child.Thread.ActiveRunId != null :
            !(await runner.InspectTaskEffectHoldsAsync(root)).IsEmpty;
    }

    // Limited to the disposable crash demonstration. The operator must
    // independently confirm exit and inspect the local effect first.
    public async Task Reconcile(string action)
    {
        var link = (await store.ReadTasksAsync(root)).Tree.Tasks.Single().Link;
        var observation = action == "recover" ? await runner.InspectTaskRunAsync(root, link.ChildThreadId)
            : (await runner.InspectTaskEffectHoldsAsync(root)).Single();
        if (observation.ThreadId != link.ChildThreadId || observation.Invocations.Single().Call.Name != "mark" ||
            File.ReadAllText(Path.Combine(directory, "marker")) != "Lima\n")
            throw new InvalidOperationException("Manual investigation required.");
        await ApplyDecision(action, observation);
    }

    private async Task ApplyDecision(string action, TaskRunObservation observation)
    {
        var operation = Guid.NewGuid();
        File.WriteAllText(Path.Combine(directory, operation + ".json"),
            JsonSerializer.Serialize(new { action, operation, observation }, Json));
        if (action is "recover" or "recover-wake")
            Console.WriteLine($"Recovery {(await runner.RecoverTaskRunAsync(observation, operation)).Status}");
        else
            Console.WriteLine($"Clear {await runner.ClearTaskEffectHoldAsync(observation, operation)}");
    }

    public static async Task Rejected(Func<Task> attempt)
    {
        try { await attempt(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidDataException("Unexpected admission");
    }

    public async Task Probe()
    {
        var tasks = (await store.ReadTasksAsync(root)).Tree.Tasks;
        var foreign = (await runner.CreateThreadAsync("lead")).Id;
        foreach (var task in tasks)
        {
            var id = task.Link.TaskId;
            var child = task.Link.ChildThreadId;
            var before = await store.ReadAsync(child, default);
            await Rejected(async () => await runner.ObserveAsync(root, id, root));
            await Rejected(async () => await runner.ObserveAsync(foreign, id, child));
            await Rejected(async () => await runner.CancelDetachedAsync(foreign, id));
            foreach (var other in tasks.Where(t => t.Link.TaskId != id))
                await Rejected(async () => await runner.ObserveAsync(root, id, other.Link.ChildThreadId));
            await Rejected(async () => await runner.RunAsync(reviewer, child, "human"));
            await Rejected(async () => await runner.EnqueueAsync(reviewer, child, QueuedInputKind.FollowUp, "human"));
            await Rejected(async () =>
            {
                await foreach (var _ in runner.DrainAsync(reviewer, child)) { }
            });
            var after = await store.ReadAsync(child, default);
            if (before.Thread != after.Thread || !after.PendingInputs.IsEmpty)
                throw new InvalidDataException();
            Console.WriteLine($"Rejected child access {child}");
        }
    }
}
