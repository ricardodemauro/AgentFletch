namespace AgentFletch;

// Under the admission gate only. Continuations cannot execute inline, and
// capturing the current generation in the same lock as the scan closes the lost-wakeup race.
internal sealed class ChangeSignal
{
    private TaskCompletionSource? _waiting;
    public Task Wait => (_waiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    public void Pulse()
    {
        _waiting?.TrySetResult();
        _waiting = null;
    }
}

internal sealed class WorkerDispatch
{
    public readonly Lock Gate = new();
    public readonly ChangeSignal Signal = new();
    public readonly HashSet<Guid> Unresolved = [];
    public bool Bound;
    public bool Reconciling;
    private int _writes;
    private TaskCompletionSource? _joined;
    public void Register() => _writes++;
    public void Unregister()
    {
        if (--_writes == 0)
        {
            _joined?.TrySetResult();
            _joined = null;
        }
    }
    public Task JoinWrites()
    {
        lock (Gate)
            return _writes == 0 ? Task.CompletedTask :
                (_joined ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }
    public void Fence()
    {
        lock (Gate)
        {
            Generation = null;
            Signal.Pulse();
        }
    }
    public object? Generation;
    public int Cursor;

    public void Quarantine(Guid runId)
    {
        lock (Gate)
        {
            Unresolved.Add(runId);
            Generation = null;
            Signal.Pulse();
        }
    }
}

internal sealed record AnswerRecord(TaskQuestion Question, Guid QuestionDeliveryId,
    Guid ParentRunId, string CallId, TaskDelivery Answer);

internal sealed partial class LinkedTree
{
    private Guid _lastHost;
    private Guid _lastWorker;

    internal LinkedTask Lookup(Guid id, Guid? child, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var task = _image.Nodes[id].Task;
            if (child.HasValue ? task.Link.ChildThreadId != child : task.Link.Mode != DelegationMode.Detached)
                throw new InvalidOperationException("Incompatible task scope.");
            return task;
        }
    }

    internal void SetWake(WakePolicy policy, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_image.Wake == policy)
                return;
            _image = _image with { Wake = policy };
            Commit();
        }
    }

    internal bool RequestWake(Guid id, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_image.Retired.Contains(id) || _image.Receipts.ContainsKey(id))
                return false;
            var item = _image.Pending[id];
            if (item.ToThreadId != Root.Id || !_image.Nodes[item.TaskId].WorkerOwned ||
                item.Kind is not (DeliveryKind.Result or DeliveryKind.Question))
                throw new InvalidOperationException("Expected a detached root notification.");
            if (_image.Requested.Contains(id))
                return false;
            _image = _image with { Requested = _image.Requested.Add(id) };
            Commit();
            return true;
        }
    }

    // Take a destination's first eligible position before filtering by owner.
    private IEnumerable<TaskDelivery> Heads(bool worker) =>
        _image.Pending.Values.Where(CanReceive).OrderBy(d => d.Position).DistinctBy(d => d.ToThreadId)
            .Where(d => _image.Nodes[d.TaskId].WorkerOwned == worker);

    private static Guid? Rotate(IEnumerable<Guid> destinations, ref Guid last)
    {
        Guid? first = null;
        foreach (var id in destinations.Order())
        {
            first ??= id;
            if (id.CompareTo(last) > 0)
                return last = id;
        }
        return first == null ? null : last = first.Value;
    }

    internal Guid? NextWorker()
    {
        if (Held)
            return null;
        var next = Rotate(Heads(true).Select(d => d.ToThreadId), ref _lastWorker);
        return next.HasValue ? First(next.Value)!.DeliveryId : null;
    }

    internal async ValueTask<HostWork> WaitForHostAsync(CancellationToken token)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
                signal = _signals.Host.Wait;
            var ready = await DecideAsync(HostHead, token, readiness: true);
            if (ready != null)
                return ready;
            if (_persistent != null)
                await Task.WhenAny(signal, Task.Delay(500, token));
            else
                await signal.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private HostWork? HostHead()
    {
        lock (_gate)
        {
            if (Held)
                return null;
            var candidates = Heads(false).Select(d => d.ToThreadId);
            var root = Snapshot(Root.Id);
            if (!_image.Paused && root.Thread.ActiveRunId == null && !root.PendingInputs.IsEmpty)
                candidates = candidates.Append(Root.Id);
            return Rotate(candidates, ref _lastHost) is Guid next ? new(Root.Id, First(next)?.DeliveryId) : null;
        }
    }
}
