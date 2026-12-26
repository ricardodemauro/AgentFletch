using System.Collections.Immutable;

namespace AgentFletch;

public sealed partial class AgentRunner
{
    public ValueTask<ImmutableArray<TaskRunObservation>> InspectTaskEffectHoldsAsync(Guid rootId, CancellationToken token = default)
    {
        var tree = Tree(rootId);
        return tree.DecideAsync(tree.Holds, token);
    }

    /// <summary>The caller attests that external effects have settled or been safely quarantined.</summary>
    public ValueTask<bool> ClearTaskEffectHoldAsync(TaskRunObservation observation, Guid operationId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var tree = Tree(observation.RootId);
        return tree.DecideAsync(() => tree.ClearHold(observation, operationId), token, operation: operationId);
    }

    public ValueTask<TaskRunObservation> InspectTaskRunAsync(Guid rootId, Guid threadId, CancellationToken token = default)
    {
        var tree = Tree(rootId);
        return tree.DecideAsync(() => tree.ObserveActive(threadId), token);
    }

    /// <summary>Only after confirming process exit and reconciling external effects.</summary>
    public ValueTask<Run> RecoverTaskRunAsync(TaskRunObservation observation, Guid operationId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var tree = Tree(observation.RootId);
        return tree.DecideAsync(() => tree.Interrupt(observation, operationId), token, operation: operationId);
    }

    public async ValueTask ReconcileTaskDispatchAsync(CancellationToken token = default)
    {
        if (_linked == null)
            throw new NotSupportedException();
        if (_dispatch != null)
            lock (_dispatch.Gate)
            {
                if (_dispatch.Bound || _dispatch.Reconciling || !_dispatch.JoinWrites().IsCompleted)
                    throw new InvalidOperationException("Dispose the worker and join outstanding writes first.");
                _dispatch.Reconciling = true;
            }
        var roots = _roots.Values.ToArray();
        List<LinkedTree> fenced = [];
        try
        {
            foreach (var tree in roots)
            {
                tree.FenceForInspection();
                fenced.Add(tree);
            }
            foreach (var tree in roots)
                await tree.ReconcileAsync(token);
            if (_dispatch != null)
                lock (_dispatch.Gate)
                {
                    if (_dispatch.Unresolved.Count != 0)
                        throw new InvalidOperationException("Unresolved task runs.");
                }
        }
        finally
        {
            foreach (var tree in fenced)
                tree.EndInspection();
            if (_dispatch != null)
                lock (_dispatch.Gate)
                    _dispatch.Reconciling = false;
        }
    }
}

internal sealed partial class LinkedTree
{
    private TaskRunObservation Observe(Guid id)
    {
        var owner = _image.Owners[id];
        return TaskEvidence.Observe(Root.Id, _store == null ? _image :
            _image with { Sequence = _store.Sequence(Root.Id) }, Snapshot(owner.Thread), id);
    }

    internal ImmutableArray<TaskRunObservation> Holds()
    {
        lock (_gate)
        {
            if (_store != null)
                _image = _store.Load(Root.Id);
            return [.. _image.Holds.Order().Select(Observe)];
        }
    }

    internal bool ClearHold(TaskRunObservation observation, Guid operation)
    {
        lock (_gate)
        {
            if (operation == Guid.Empty)
                throw new ArgumentException("Require an operation ID.");
            if (_store != null)
                _image = _store.Load(Root.Id);
            var run = observation.RunId;
            var request = new TaskClearance(run, TaskEvidence.Digest(observation));
            if (_image.Recoveries.ContainsKey(operation)) throw new InvalidOperationException("Operation ID reused.");
            if (_image.Clearances.TryGetValue(operation, out var previous))
                return previous == request ? true : throw new InvalidOperationException("Operation ID reused.");
            if (_store?.Committed(null, operation) == true)
                throw new InvalidOperationException("Operation ID reused.");
            if (!_image.Owners.TryGetValue(run, out var owner) || owner.Thread != observation.ThreadId || owner.Nonce != observation.OwnerNonce)
                throw new InvalidOperationException("Wrong run.");
            if (_image.Clearances.Values.Any(c => c.RunId == run))
                return false;
            if (!_image.Holds.Contains(run) || request.ObservationDigest != TaskEvidence.Digest(Observe(run)) ||
                observation.Status == RunStatus.Running || Snapshot(owner.Thread).Thread.ActiveRunId == run ||
                observation.Invocations.Any(c => c.Result == null))
                throw new InvalidOperationException("Stale or unsettled effect.");
            _image = _image with { Holds = _image.Holds.Remove(run), Clearances = _image.Clearances.Add(operation, request) };
            Commit(operation: operation, clearance: observation);
            return true;
        }
    }

    internal TaskRunObservation ObserveActive(Guid thread)
    {
        lock (_gate)
        {
            if (_persistent == null)
                throw new NotSupportedException();
            var snapshot = Snapshot(thread);
            return Observe(snapshot.Thread.ActiveRunId ?? throw new InvalidOperationException("No active run."));
        }
    }

    internal Run Interrupt(TaskRunObservation observation, Guid operation)
    {
        if (_persistent == null)
            throw new NotSupportedException();
        if (operation == Guid.Empty)
            throw new ArgumentException("Require an operation ID.");
        var id = observation.RunId;
        var thread = observation.ThreadId;
        var before = Snapshot(thread);
        if (_image.Clearances.ContainsKey(operation)) throw new InvalidOperationException("Operation ID reused.");
        if (_image.Recoveries.TryGetValue(operation, out var prior))
            return prior == TaskEvidence.Digest(observation) ? before.Runs.Single(x => x.Id == id) :
                throw new InvalidOperationException("Recovery operation ID reused.");
        if (before.Thread.ActiveRunId != id || TaskEvidence.Digest(Observe(id)) != TaskEvidence.Digest(observation))
            throw new InvalidOperationException("Stale recovery.");
        var run = before.Runs.Single(r => r.Id == id) with { Status = RunStatus.Interrupted };
        var pending = observation.Invocations.Where(c => c.Result == null).Select(c =>
            new ToolResultBlock(c.Call.CallId, c.Call.Name, c.Status == InvocationStatus.Executing ?
                "Interrupted. External outcome unknown. Do not retry." : "Interrupted before execution.", true)).ToArray();
        ImmutableArray<AgentMessage> pairs = pending.Length == 0 ? [] : [new(thread,id,before.Messages.Length,
            DateTimeOffset.UtcNow,MessageRole.Tool,pending)];
        if (observation.Invocations.Any(c => c.Status is InvocationStatus.Executing or InvocationStatus.Uncertain))
            _image = _image with { Holds = _image.Holds.Add(id) };
        if (run.DeliveryId is Guid key)
            _image = _image with { Receipts = _image.Receipts.SetItem(key, _image.Receipts[key] with { Status = RunStatus.Interrupted }) };
        using var stops = new PendingStops();
        if (thread == Root.Id)
            _image = _image with { Paused = true };
        else
            Close(_image.Owner(thread)!, new(DelegationStatus.Interrupted, null, null), stops, thread);
        _image = _image with { Recoveries = _image.Recoveries.Add(operation, TaskEvidence.Digest(observation)) };
        Commit(before, terminal: run, stops: stops, operation: operation, recovery: observation, pairs: pairs);
        return run;
    }

    internal void FenceForInspection()
    {
        lock (_gate)
        {
            if (_reconciling || _active.Count != 0 || _queueChanging)
                throw new InvalidOperationException("Join active streams and queue writes first.");
            _reconciling = true;
        }
    }

    internal void EndInspection()
    {
        lock (_gate)
        {
            _reconciling = false;
            _signals.Pulse();
        }
    }

    internal async ValueTask ReconcileAsync(CancellationToken token)
    {
        await _serial.WaitAsync(token);
        try
        {
            HashSet<Guid> resolved = [];
            // Either a proven rollback or a matching commit permits a fresh
            // queue read. A failed proof keeps the key and the admission fence.
            if (_queueProof is { } proof)
                _ = await proof.Verify(token);
            foreach (var write in _uncertainWrites.Values)
            {
                bool installed = _persistent != null ? await _persistent.ProveAsync(write) : _store!.Committed(Root.Id, write.Operation);
                if (!installed && write.Claim != null)
                    resolved.Add(write.Claim.Run.Id);
            }
            var view = _persistent == null ? null : await _persistent.ReadViewAsync(Root.Id, token);
            lock (_gate)
            {
                _view = view;
                _image = view?.Image ?? _store!.Load(Root.Id);
                foreach (var (run, owner) in _image.Owners)
                {
                    var snapshot = Snapshot(owner.Thread);
                    var fact = snapshot.Runs.Single(r => r.Id == run);
                    var calls = snapshot.Invocations.Where(c => c.RunId == run).ToArray();
                    if (fact.Status == RunStatus.Running || snapshot.Thread.ActiveRunId == run ||
                        calls.Length != fact.ToolCalls || calls.Any(c => c.Result == null))
                        continue;
                    // A proven terminal lease permits inspection and clearance.
                    // A separate effect hold still blocks admission and dispatch.
                    _abandoned.Remove(run);
                    if (_image.Holds.Contains(run))
                        continue;
                    if (calls.Any(c => c.Status == InvocationStatus.Uncertain) && !_image.Clearances.Values.Any(c => c.RunId == run))
                        continue;
                    resolved.Add(run);
                }
                _abandoned.ExceptWith(resolved);
                if (_abandoned.Count != 0)
                    throw new InvalidOperationException("Unsettled task run.");
                // This gate is also the worker lifecycle gate. Retire IDs here
                // before losing the only evidence for a rolled-back admission,
                // even if inspection of another root later fails or is cancelled.
                _dispatch?.Unresolved.ExceptWith(resolved);
                _uncertainWrites.Clear();
                _queueProof = null;
                _proofPending = false;
            }
        }
        finally { _serial.Release(); }
    }
}
