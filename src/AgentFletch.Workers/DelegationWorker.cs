using System.Collections.Immutable;

namespace AgentFletch.Workers;

public enum WorkerState { Stopped, Running, Stopping, Faulted, Disposed }
public sealed record WorkerStop(ImmutableArray<Guid> UnresolvedRunIds);
public sealed class WorkerFaultException : InvalidOperationException
{
    public WorkerStop Report { get; }
    internal WorkerFaultException(WorkerStop report) : base("Worker dispatch failed.") => Report = report;
}

/// <summary>One bounded set of delivery consumers per delegating runner.</summary>
public sealed class DelegationWorker : IAsyncDisposable
{
    private readonly AgentRunner _runner;
    private readonly WorkerDispatch _dispatch;
    private readonly int _maxConcurrency;
    private Task<WorkerStop> _completion = Task.FromResult(new WorkerStop([]));
    private Task? _disposal;
    private WorkerState _state;
    private bool _failed;

    public DelegationWorker(AgentRunner runner, int maxConcurrency = 4)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);
        _runner = runner;
        _maxConcurrency = maxConcurrency;
        _dispatch = runner.Dispatch;
        lock (_dispatch.Gate)
        {
            if (_dispatch.Reconciling || _dispatch.Bound || _dispatch.Unresolved.Count != 0)
                throw new InvalidOperationException("Worker already bound or unresolved.");
            _dispatch.Bound = true;
        }
    }

    public WorkerState State
    {
        get
        {
            lock (_dispatch.Gate)
                return _state == WorkerState.Running && _dispatch.Generation == null ? WorkerState.Stopping : _state;
        }
    }

    public Task<WorkerStop> Completion
    {
        get { lock (_dispatch.Gate) return _completion; }
    }

    public ValueTask StartAsync(CancellationToken token = default)
    {
        lock (_dispatch.Gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_state != WorkerState.Stopped)
                throw new InvalidOperationException("Worker is not stopped.");
            var generation = new object();
            _dispatch.Generation = generation;
            _state = WorkerState.Running;
            var done = new TaskCompletionSource<WorkerStop>(TaskCreationOptions.RunContinuationsAsynchronously);
            _completion = done.Task;
            _ = JoinAsync(generation, done);
        }
        return ValueTask.CompletedTask;
    }

    // Every consumer owns exactly one permit, including during stream cleanup.
    private async Task ConsumeAsync(object generation)
    {
        Guid? activeRun = null;
        try
        {
            while (await _runner.WaitForWorkerAsync(generation).ConfigureAwait(false) is { } next)
            {
                await foreach (var item in _runner.RunWorkerAsync(next.Root, next.Delivery, generation).ConfigureAwait(false))
                {
                    // A stream failure between these events leaves settlement unconfirmed.
                    if (item is RunStarted)
                        activeRun = item.RunId;
                    if (item is RunEnded)
                        activeRun = null;
                }
            }
        }
        catch (Exception failure)
        {
            lock (_dispatch.Gate)
            {
                if (activeRun is Guid id && (failure as SettledDeliveryException)?.RunId != id)
                    _dispatch.Quarantine(id);
                _failed = true;
                CloseAdmission();
            }
        }
    }

    private async Task JoinAsync(object generation, TaskCompletionSource<WorkerStop> done)
    {
        await Task.WhenAll(Enumerable.Range(0, _maxConcurrency)
            .Select(_ => Task.Run(() => ConsumeAsync(generation)))).ConfigureAwait(false);
        await _dispatch.JoinWrites().ConfigureAwait(false);
        lock (_dispatch.Gate)
        {
            var report = new WorkerStop([.. _dispatch.Unresolved.Order()]);
            _state = _failed || !report.UnresolvedRunIds.IsEmpty ? WorkerState.Faulted : WorkerState.Stopped;
            if (_failed)
                done.SetException(new WorkerFaultException(report));
            else
                done.SetResult(report);
        }
    }

    private void CloseAdmission()
    {
        if (_state != WorkerState.Running)
            return;
        _state = WorkerState.Stopping;
        _dispatch.Generation = null;
        _dispatch.Signal.Pulse();
    }

    public ValueTask<WorkerStop> StopAsync(CancellationToken token = default)
    {
        lock (_dispatch.Gate)
        {
            CloseAdmission();
            return new(_completion.WaitAsync(token));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_dispatch.Gate)
        {
            if (_disposal == null)
            {
                CloseAdmission();
                _disposal = DisposeCoreAsync();
            }
            return new(_disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            var report = await _completion.ConfigureAwait(false);
            if (!report.UnresolvedRunIds.IsEmpty)
                throw new InvalidOperationException("Worker has unresolved effects.");
        }
        finally
        {
            lock (_dispatch.Gate)
            {
                _state = WorkerState.Disposed;
                _dispatch.Bound = false;
            }
        }
    }
}
