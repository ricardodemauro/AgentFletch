using System.Collections.Immutable;

namespace AgentFletch;

internal sealed partial class LinkedTree
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly IPersistentTaskStore? _persistent;
    private TaskView? _view;
    private TaskChange? _proposal;
    private PendingStops? _pendingStops;
    private readonly Dictionary<Guid, TaskChange> _uncertainWrites = [];
    private bool _reconciling;

    private ThreadSnapshot Snapshot(Guid id) => _view?.Threads[id] ?? _store!.Snapshot(id);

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
        Guid? correlation = null, bool readiness = false)
    {
        token.ThrowIfCancellationRequested();
        if (_persistent == null)
            return decide();
        await _serial.WaitAsync(token).ConfigureAwait(false);
        PendingStops? confirmed = null;
        try
        {
            for (int attempt = 0; attempt < 64; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var view = _view;
                if (!readiness || view == null || view.Image.Sequence != await _persistent.SequenceAsync(Root.Id, token))
                {
                    view = await _persistent.ReadViewAsync(Root.Id, token).ConfigureAwait(false);
                    Validate(view);
                }
                if (correlation is Guid id && !view.Image.Nodes.ContainsKey(id) &&
                    !view.Image.Published.ContainsKey(id) && await _persistent.ForeignAsync(Root.Id, id, token))
                    throw new InvalidOperationException("Foreign correlation.");
                T result;
                TaskChange? proposal;
                Dictionary<Guid, LinkedTurn> active;
                lock (_gate)
                {
                    EnsureAvailable();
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
                    var run = proposal.Claim?.Run ?? proposal.Terminal;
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
                    catch
                    {
                        lock (_gate)
                        {
                            _current = null;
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
                        else if (_current != null)
                        {
                            _image = proposal.Next;
                            confirmed = _pendingStops;
                            confirmed?.Confirm();
                        }
                        // A fault ends this local stream. Never leave a proposed turn
                        // registered as an executor. The durable lease remains fenced.
                        if (faulted && (proposal.Claim?.Run ?? proposal.Terminal) is Run ended &&
                            _active.GetValueOrDefault(ended.ThreadId)?.Claim.Run.Id == ended.Id)
                            _active.Remove(ended.ThreadId);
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

    internal async ValueTask ChangeAsync(Action change, CancellationToken token = default) =>
        _ = await DecideAsync(() => { change(); return true; }, token);

    internal async ValueTask RefreshAsync() =>
        _ = await DecideAsync(() => _image.Version);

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
                await ChangeAsync(() => CancelRun(turn));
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
