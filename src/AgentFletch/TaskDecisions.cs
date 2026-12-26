using System.Collections.Immutable;

namespace AgentFletch;

internal readonly record struct SteeringDecision(bool Checked, InputClaim? Claim);

internal sealed partial class LinkedTree
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly IPersistentTaskStore? _persistent;
    private TaskView? _view;
    private readonly SemaphoreSlim _queueSerial = new(1, 1);
    private TaskWriteProof? _queueProof;
    private bool _queueChanging;
    private TaskChange? _proposal;
    private PendingStops? _pendingStops;
    private readonly Dictionary<Guid, TaskChange> _uncertainWrites = [];
    private bool _reconciling;

    private ThreadSnapshot Snapshot(Guid id) => _view?.Threads[id] ?? _store!.Snapshot(id);

    // Serialize queue mutations with automatic steering only. In-flight
    // settlement, stop and inspection of other roots never wait on queue I/O.
    internal async ValueTask<T> ChangeQueueAsync<T>(Func<ValueTask<T>> write, CancellationToken token)
    {
        await _queueSerial.WaitAsync(token);
        try
        {
            lock (_gate)
            {
                if (_reconciling || _dispatch?.Reconciling == true || _queueProof != null)
                    throw new InvalidOperationException("Queue requires reconciliation.");
                _queueChanging = true;
            }
            try { return await TrackQueueWriteAsync(write); }
            finally
            {
                lock (_gate)
                {
                    _queueChanging = false;
                    _signals.Pulse();
                }
            }
        }
        finally { _queueSerial.Release(); }
    }

    internal async ValueTask<SteeringDecision> SteerAsync(Func<ValueTask<InputClaim?>> steer,
        bool hasFinal, CancellationToken token)
    {
        // Final text can settle immediately. A tool batch needs an authoritative
        // steering check before another model call, so wait for the writer.
        if (!await _queueSerial.WaitAsync(hasFinal ? 0 : Timeout.Infinite, token))
            return new(false, null);
        try
        {
            lock (_gate)
                if (_queueProof != null)
                    return new(false, null);
            return new(true, await TrackQueueWriteAsync(steer));
        }
        finally { _queueSerial.Release(); }
    }

    private async ValueTask<T> TrackQueueWriteAsync<T>(Func<ValueTask<T>> write)
    {
        try { return await write(); }
        catch (Exception error) when (error is ITaskWriteFailure { Unresolved: { } proof })
        {
            lock (_gate)
                _queueProof = proof;
            throw;
        }
    }

    internal async ValueTask InitializeAsync(bool attach, CancellationToken token)
    {
        if (attach)
        {
            _view = await _persistent!.ReadViewAsync(Root.Id, token);
            Validate(_view);
            _image = _view.Image;
            return;
        }
        _image = _image with { Policy = _policy.Identity };
        var create = new TaskChange(Root.Id, null, _image, Create: Root);
        try
        {
            if (_persistent == null ? !_store!.TryCommit(create, _signals) :
                !await _persistent.ApplyAsync(create, token))
                throw new InvalidOperationException("Duplicate root.");
        }
        catch (Exception e)
        {
            if (_persistent != null)
            {
                try
                {
                    if (await _persistent.ProveAsync(create))
                        return;
                }
                catch (Exception proofError) { e.Data["ProofFailure"] = proofError.GetType().Name; }
            }
            e.Data["RootId"] = Root.Id;
            e.Data["OperationId"] = create.Operation;
            throw;
        }
    }

    private void Validate(TaskView view)
    {
        if (view.Image.Policy != _policy.Identity || view.Threads[Root.Id].Thread.AgentId != Root.AgentId)
            throw new InvalidOperationException("Incompatible delegation policy.");
        foreach (var node in view.Image.Nodes.Values)
            _policy.ValidateLink(node.Link, view.Threads[node.Link.ParentThreadId].Thread.AgentId);
    }

    // Stage exactly one immutable change while holding the local gate. The root
    // semaphore serializes local decisions, never independent roots or model work.
    internal async ValueTask<T> DecideAsync<T>(Func<T> decide, CancellationToken token = default,
        Guid? correlation = null, bool readiness = false, LinkedTurn? owner = null, Guid? operation = null)
    {
        token.ThrowIfCancellationRequested();
        if (_persistent == null)
        {
            lock (_gate)
            {
                if (owner == null)
                    EnsureAvailable();
                else if (_current == null)
                    _image = _store!.Load(Root.Id);
            }
            return decide();
        }
        await _serial.WaitAsync(token).ConfigureAwait(false);
        PendingStops? confirmed = null;
        try
        {
            for (int attempt = 0; attempt < 64; attempt++)
            {
                token.ThrowIfCancellationRequested();
                // Read usage before the view. A matching retry must see the
                // committed request even if another writer just won the ID.
                var used = operation.HasValue && await _persistent.OperationUsedAsync(operation.Value, token);
                var view = _view;
                if (!readiness || view == null || view.Image.Sequence != await _persistent.SequenceAsync(Root.Id, token))
                {
                    view = await _persistent.ReadViewAsync(Root.Id, token).ConfigureAwait(false);
                    Validate(view);
                }
                if (used && !view.Image.Clearances.ContainsKey(operation!.Value) && !view.Image.Recoveries.ContainsKey(operation.Value))
                    throw new InvalidOperationException("Operation ID reused.");
                if (correlation is Guid id && !view.Image.Nodes.ContainsKey(id) &&
                    !view.Image.Published.ContainsKey(id) && await _persistent.ForeignAsync(Root.Id, id, token))
                    throw new InvalidOperationException("Foreign correlation.");
                T result;
                TaskChange? proposal;
                Dictionary<Guid, LinkedTurn> active;
                lock (_gate)
                {
                    // A failed proof closes admission. A live sibling still owns
                    // its exact lease and must be able to finish or cancel it.
                    if (owner == null)
                        EnsureAvailable();
                    else if (_active.GetValueOrDefault(owner.Claim.Run.ThreadId) != owner)
                    {
                        // A late cancellation is harmless after settlement.
                        if (view.Threads[owner.Claim.Run.ThreadId].Thread.ActiveRunId == owner.Claim.Run.Id)
                            throw new InvalidOperationException("Missing local owner.");
                    }
                    _view = view;
                    _image = view.Image;
                    _proposal = null;
                    _pendingStops = null;
                    active = new(_active);
                    try
                    {
                        result = decide();
                        proposal = _proposal;
                        if (proposal == null)
                            return result;
                        _dispatch?.Register();
                    }
                    finally
                    {
                        _image = view.Image;
                    }
                }

                bool installed = false;
                bool faulted = false;
                try
                {
                    installed = await _persistent.ApplyAsync(proposal, token).ConfigureAwait(false);
                    if (!installed)
                        continue;
                    return result;
                }
                catch (Exception error)
                {
                    faulted = true;
                    var run = proposal.Claim?.Run ?? proposal.Terminal ??
                        (proposal.Authorization != null ? owner!.Claim.Run : null);
                    error.Data["OperationId"] = proposal.Operation;
                    error.Data["RootId"] = Root.Id;
                    bool worker = proposal.Recovery == null && run?.DeliveryId is Guid key &&
                        proposal.Next.Nodes[proposal.Next.Receipts[key].Delivery.TaskId].WorkerOwned;
                    if (worker)
                        _dispatch!.Fence();
                    try
                    {
                        installed = await _persistent.ProveAsync(proposal).ConfigureAwait(false);
                        if (installed)
                            _view = await _persistent.ReadViewAsync(Root.Id, default);
                    }
                    catch (Exception proofError)
                    {
                        installed = false;
                        proofError.Data["OperationId"] = proposal.Operation;
                        proofError.Data["RootId"] = Root.Id;
                        lock (_gate)
                        {
                            _proofPending = true;
                            _uncertainWrites[proposal.Operation] = proposal;
                            if (worker)
                                _dispatch!.Quarantine(run!.Id);
                        }
                        throw;
                    }
                    if (installed && worker && proposal.Terminal != null &&
                        Settled(proposal.Terminal, proposal.Expected!, proposal.Final, _view!.Image))
                        throw new SettledDeliveryException(run!.Id, error);
                    if (worker && installed && proposal.Claim != null)
                        _dispatch!.Quarantine(run!.Id);
                    throw;
                }
                finally
                {
                    lock (_gate)
                    {
                        if (!installed)
                            _active = active;
                        else
                        {
                            _image = faulted ? _view!.Image : proposal.Next;
                            confirmed = _pendingStops;
                            confirmed?.Confirm();
                        }
                        // A fault ends this local stream. Never leave a proposed turn
                        // registered as an executor. The durable lease remains fenced.
                        if (faulted && proposal.Recovery == null && (proposal.Claim?.Run ?? proposal.Terminal) is Run ended)
                        {
                            if (_active.GetValueOrDefault(ended.ThreadId)?.Claim.Run.Id == ended.Id)
                                _active.Remove(ended.ThreadId);
                            if (proposal.Claim != null && (installed || _uncertainWrites.ContainsKey(proposal.Operation)) ||
                                proposal.Terminal != null && !installed)
                            {
                                _abandoned.Add(ended.Id);
                                _proofPending = true;
                            }
                        }
                        _dispatch?.Unregister();
                        _signals.Pulse();
                    }
                }
            }
            throw new InvalidOperationException("Task store contention limit.");
        }
        finally
        {
            _serial.Release();
            confirmed?.Dispose();
        }
    }

    // An exception during authorization or a conversation checkpoint can end
    // a stream without reaching Finish. Keep the durable lease and exact ID,
    // but retire the local executor so later reconciliation can inspect it.
    private readonly HashSet<Guid> _abandoned = [];
    internal async ValueTask EndStreamAsync(LinkedTurn turn)
    {
        if (_persistent == null)
            return;
        await _serial.WaitAsync();
        try
        {
            lock (_gate)
            {
                var run = turn.Claim.Run;
                if (_active.GetValueOrDefault(run.ThreadId) != turn)
                    return;
                _active.Remove(run.ThreadId);
                _abandoned.Add(run.Id);
                _proofPending = true;
                if (turn.WorkerOwned)
                    _dispatch!.Quarantine(run.Id);
                _signals.Pulse();
            }
        }
        finally { _serial.Release(); }
    }

    internal async ValueTask ChangeAsync(Action change, CancellationToken token = default) =>
        _ = await DecideAsync(() => { change(); return true; }, token);

    internal async ValueTask RefreshAsync(LinkedTurn owner) =>
        _ = await DecideAsync(() => _image.Version, owner: owner);

    internal async ValueTask CancelAsync(LinkedTurn owner) =>
        _ = await DecideAsync(() => { CancelRun(owner); return true; }, owner: owner);

    // Active streams on this root share one outstanding delayed read. The
    // last observer cancels and joins it before returning to the caller.
    private sealed class StopRead
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly Task<ImmutableHashSet<Guid>> Read;
        public StopRead(LinkedTree tree) => Read = tree.ReadStopsAsync(Stop.Token);
        public int Users;
    }

    private StopRead? _stopRead;

    private async Task<ImmutableHashSet<Guid>> ReadStopsAsync(CancellationToken token)
    {
        await Task.Delay(250, token).ConfigureAwait(false);
        return await _persistent!.StoppedAsync(Root.Id, token).ConfigureAwait(false);
    }

    private async ValueTask<bool> ObserveStopAsync(Guid run, CancellationToken token)
    {
        StopRead poll;
        lock (_gate)
        {
            if (_stopRead == null || _stopRead.Read.IsCompleted)
            {
                _stopRead = new StopRead(this);
            }
            poll = _stopRead;
            poll.Users++;
        }
        try
        {
            return (await poll.Read.WaitAsync(token)).Contains(run);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --poll.Users == 0;
                if (last && _stopRead == poll)
                    _stopRead = null;
            }
            if (last)
            {
                using var stop = poll.Stop;
                await stop.CancelAsync();
                try { await poll.Read; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    internal async Task WatchStopAsync(LinkedTurn turn, CancellationToken caller, CancellationToken token)
    {
        if (_persistent == null)
            return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller, token);
        try
        {
            while (!await ObserveStopAsync(turn.Claim.Run.Id, lifetime.Token))
                lifetime.Token.ThrowIfCancellationRequested();
            await turn.Stop.CancelAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (caller.IsCancellationRequested && !token.IsCancellationRequested)
                await CancelAsync(turn);
        }
        catch
        {
            if (turn.WorkerOwned)
                _dispatch!.Fence();
            await turn.Stop.CancelAsync();
            throw;
        }
    }
}
