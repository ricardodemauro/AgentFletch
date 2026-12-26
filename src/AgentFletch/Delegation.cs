using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AgentFletch.Workers")]
[assembly: InternalsVisibleTo("AgentFletch.IntegrationTests")]

namespace AgentFletch;

public sealed record DetachedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record WakePolicy(bool Completion = true, bool Clarification = true);
public sealed record HostWork(Guid RootThreadId, Guid? DeliveryId);
public sealed record TaskState(long Version, WakePolicy Wake, LinkedState Tree,
    ImmutableArray<Guid> RequestedWakes, ImmutableArray<Guid> AuthorizedDeliveries,
    ImmutableArray<Guid> RetiredDeliveries);
public interface IDelegationTaskStore : IQueuedAgentStore
{
    ValueTask<TaskState> ReadTasksAsync(Guid rootThreadId, CancellationToken token = default);
}

public sealed record TaskObservation(Guid TaskId, Guid ChildThreadId, DelegationStatus Status,
    TaskQuestion? OpenQuestion, TaskOutcome? Outcome);
public interface ITaskObservation
{
    ValueTask<TaskObservation> ReadAsync(CancellationToken token = default);
}

public sealed partial class AgentRunner
{
    private readonly ConcurrentDictionary<Guid, byte> _handoffRoots = new();
    private readonly WorkerDispatch? _dispatch;
    internal WorkerDispatch Dispatch => _dispatch ?? throw new InvalidOperationException("Delegating runner required.");

    public static AgentRunner CreateDelegating(IDelegationTaskStore store, AgentRegistry registry,
        IEnumerable<LinkedRoute> linked, IEnumerable<DetachedRoute> detached,
        LinkedLimits? limits = null, IEnumerable<HandoffRoute>? handoffs = null,
        int maxHandoffDepth = 1, int maxSwitchesPerEpisode = 8)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(detached);
        if (store is not (IAtomicTaskStore or IPersistentTaskStore) || handoffs != null && store is not IHandoffStore)
            throw new NotSupportedException("Atomic delegation and requested handoff capabilities required.");
        return new(store, new LinkedPolicy(registry, linked, limits ?? new(), detached),
            handoffs == null ? null : new(registry, handoffs, maxHandoffDepth, maxSwitchesPerEpisode));
    }

    public async ValueTask<AgentThread> CreateHandoffRootAsync(string agentId, CancellationToken token = default)
    {
        if (_policy == null || _dispatch == null)
            throw new InvalidOperationException("Delegating runner with handoff routes required.");
        var root = await Handoffs.CreateHandoffThreadAsync(_policy.Registry.Get(agentId).Definition.Id, token);
        _handoffRoots[root.Id] = 0;
        return root;
    }

    private LinkedTree Delegating(Guid root, Guid? key = null)
    {
        _ = Dispatch;
        return Tree(root, key);
    }

    public ValueTask<HostWork> WaitForHostWorkAsync(Guid rootThreadId, CancellationToken token = default) =>
        Delegating(rootThreadId).WaitForHostAsync(token);

    public IAsyncEnumerable<AgentEvent> DrainReadyAsync(AgentDefinition agent, Guid rootThreadId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _ = Delegating(rootThreadId);
        return EpisodeAsync(agent, rootThreadId, null, token, readyOnly: true);
    }

    public ValueTask<LinkedTask> GetDetachedAsync(Guid rootThreadId, Guid taskId, CancellationToken token = default)
    {
        var tree = Delegating(rootThreadId, taskId);
        return tree.DecideAsync(() => tree.Lookup(taskId, null, token), token, taskId);
    }

    public ValueTask<bool> CancelDetachedAsync(Guid rootThreadId, Guid taskId, CancellationToken token = default)
    {
        var tree = Delegating(rootThreadId, taskId);
        return tree.DecideAsync(() => tree.Cancel(taskId, token, DelegationMode.Detached), token, taskId);
    }

    public ValueTask SetWakeAsync(Guid rootThreadId, WakePolicy policy, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var tree = Delegating(rootThreadId);
        return tree.ChangeAsync(() => tree.SetWake(policy, token), token);
    }

    public ValueTask<bool> RequestWakeAsync(Guid rootThreadId, Guid deliveryId, CancellationToken token = default)
    {
        var tree = Delegating(rootThreadId, deliveryId);
        return tree.DecideAsync(() => tree.RequestWake(deliveryId, token), token, deliveryId);
    }

    public async ValueTask<ITaskObservation> ObserveAsync(Guid rootThreadId, Guid taskId,
        Guid childThreadId, CancellationToken token = default)
    {
        var tree = Tree(rootThreadId, taskId);
        _ = await tree.DecideAsync(() => tree.Lookup(taskId, childThreadId, token), token, taskId);
        return new Observation(tree, taskId, childThreadId);
    }

    private sealed class Observation(LinkedTree tree, Guid id, Guid child) : ITaskObservation
    {
        public async ValueTask<TaskObservation> ReadAsync(CancellationToken token = default)
        {
            var task = await tree.DecideAsync(() => tree.Lookup(id, child, token), token);
            return new TaskObservation(id, child, task.Status, task.OpenQuestion, task.Outcome);
        }
    }

    internal async ValueTask<(Guid Root, Guid Delivery)?> WaitForWorkerAsync(object generation)
    {
        var dispatch = Dispatch;
        while (true)
        {
            Task signal;
            LinkedTree[] roots;
            int first;
            lock (dispatch.Gate)
            {
                if (dispatch.Generation != generation)
                    return null;
                roots = _roots.Values.ToArray();
                first = roots.Length == 0 ? 0 : dispatch.Cursor % roots.Length;
                signal = dispatch.Signal.Wait;
            }
            for (int i = 0; i < roots.Length; i++)
            {
                var index = (first + i) % roots.Length;
                var tree = roots[index];
                if (await tree.DecideAsync(() =>
                {
                    lock (dispatch.Gate)
                        return dispatch.Generation == generation ? tree.NextWorker() : null;
                }, readiness: true) is Guid id)
                {
                    lock (dispatch.Gate)
                        dispatch.Cursor = index + 1;
                    return (tree.Root.Id, id);
                }
            }
            if (_store is IPersistentTaskStore)
                await Task.WhenAny(signal, Task.Delay(500));
            else
                await signal.ConfigureAwait(false);
        }
    }

    internal IAsyncEnumerable<AgentEvent> RunWorkerAsync(Guid root, Guid delivery, object generation) =>
        EpisodeAsync(null, root, null, default, delivery: delivery, generation: generation);
}
