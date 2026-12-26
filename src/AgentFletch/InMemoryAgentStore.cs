using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace AgentFletch;

/// <summary>Ephemeral conversation history and run leases scoped to this store instance.</summary>
public sealed partial class InMemoryAgentStore : IHandoffStore, ILinkedStore
{
    private sealed class Conversation(AgentThread thread, bool marked, Lock? gate = null)
    {
        public long NextPosition;
        public readonly Lock Gate = gate ?? new();
        public ThreadSnapshot Snapshot = new(thread, [], []) { Handoffs = marked ? new(thread.AgentId, [], null) : null };
    }

    private readonly ConcurrentDictionary<Guid, Conversation> _threads = new();
    private readonly ConcurrentDictionary<Guid, Guid> _runOwners = new();

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken) =>
        Create(agentId, false, cancellationToken);

    public ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token) =>
        Create(agentId, true, token);

    private ValueTask<AgentThread> Create(string agentId, bool marked, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var thread = new AgentThread(Guid.NewGuid(), agentId, 0, null);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_threads.TryAdd(thread.Id, new Conversation(thread, marked)))
            throw new InvalidOperationException("Duplicate thread ID.");

        return ValueTask.FromResult(thread);
    }

    public ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var conversation = _threads[threadId];
        lock (conversation.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(conversation.Snapshot);
        }
    }

    public ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.Input);
        cancellationToken.ThrowIfCancellationRequested();
        if (run.DeliveryId != null || run.ContinuationOf != null || run.Id == Guid.Empty || run.Status != RunStatus.Created || run.Failure != null ||
            run.ModelCalls != 0 || run.ToolCalls != 0)
            throw new ArgumentException("Expected a new run with a nonempty ID.", nameof(run));

        return ValueTask.FromResult(Start(run.ThreadId, expectedRevision, run, null, null, cancellationToken)!.Lease);
    }

    public ValueTask<InputClaim?> StartNextAsync(Guid threadId, long revision, QueueModes modes,
        RunLimits limits, CancellationToken token) =>
        ValueTask.FromResult(Start(threadId, revision, null, modes, limits, token));

    public ValueTask<InputClaim?> TryStartContinuationAsync(Guid threadId, Guid sourceRunId,
        long expectedRevision, CancellationToken token) =>
        ValueTask.FromResult(Start(threadId, expectedRevision, null, null, null, token, sourceRunId));

    public ValueTask<AgentThread?> TryCommitHandoffAsync(Run completed, long expectedRevision,
        HandoffChange change, CancellationToken token)
    {
        var conversation = _threads[completed.ThreadId];
        lock (conversation.Gate)
        {
            token.ThrowIfCancellationRequested();
            var current = conversation.Snapshot;
            if (current.Thread.Revision != expectedRevision || current.Thread.ActiveRunId != completed.Id)
                throw new InvalidOperationException("Stale revision or missing lease.");
            if (!current.PendingInputs.IsEmpty)
                return ValueTask.FromResult<AgentThread?>(null);
            var next = HandoffHistory.Publish(Advance(current, completed, expectedRevision, []), change);
            token.ThrowIfCancellationRequested();
            conversation.Snapshot = next;
            return ValueTask.FromResult<AgentThread?>(next.Thread);
        }
    }

    private InputClaim? Start(Guid threadId, long revision, Run? run, QueueModes? modes,
        RunLimits? limits, CancellationToken token, Guid? source = null, bool linked = false)
    {
        var conversation = _threads[threadId];
        lock (conversation.Gate)
        {
            token.ThrowIfCancellationRequested();
            var current = conversation.Snapshot;
            if ((current.LinkedRootId != null) != linked)
                throw new InvalidOperationException("Incompatible admission mode.");
            if (source.HasValue)
            {
                run = HandoffHistory.Start(current, source.Value);
                if (run == null)
                    return null;
            }
            else if (current.Handoffs?.Pending != null)
                throw new InvalidOperationException("Reserved continuation.");
            if (current.Thread.Revision != revision || current.Thread.ActiveRunId != null)
                throw new InvalidOperationException("Stale revision or busy thread.");

            var pending = current.PendingInputs;
            ImmutableArray<AgentMessage> inputs;
            if (source.HasValue || run?.DeliveryId != null)
                inputs = [];
            else if (run == null)
            {
                var batch = InputQueue.Select(pending, modes!, false, limits!);
                if (batch.IsEmpty)
                    return null;
                run = new(Guid.NewGuid(), threadId, batch[0].Text, RunStatus.Created);
                inputs = InputQueue.Messages(batch, run, current.Messages.Length);
                pending = pending.RemoveRange(batch);
            }
            else
            {
                if (!pending.IsEmpty)
                    throw new InvalidOperationException("Drain or clear pending inputs first.");
                inputs = [new(threadId, run.Id, current.Messages.Length, DateTimeOffset.UtcNow,
                    MessageRole.User, [new TextBlock(run.Input)])];
            }

            run = run! with { Status = RunStatus.Running };
            var next = current with
            {
                Thread = current.Thread with { Revision = checked(revision + 1), ActiveRunId = run.Id },
                Messages = current.Messages.AddRange(inputs),
                Runs = current.Runs.Add(run),
                Handoffs = current.Handoffs is { } state ? state with { Pending = null } : null,
                PendingInputs = pending
            };
            token.ThrowIfCancellationRequested();
            if (!_runOwners.TryAdd(run.Id, threadId))
                throw new InvalidOperationException("Run ID already used.");
            conversation.Snapshot = next;
            return new(next.Thread, run, inputs, pending);
        }
    }

    public ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, CancellationToken token) =>
        EnqueueAsync(threadId, agentId, kind, text, commandId, limits, null, token);

    public ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, QueueCondition? condition, CancellationToken token)
    {
        var conversation = _threads[threadId];
        lock (conversation.Gate)
        {
            var current = conversation.Snapshot;
            if (current.LinkedRootId is Guid root && root != threadId || current.Thread.AgentId != agentId || current.Thread.ActiveRunId == null)
                throw new InvalidOperationException("Expected an active thread for this agent.");
            var item = new QueuedInput(conversation.NextPosition, kind, text, commandId);
            condition?.Check(current.Thread, current.PendingInputs);
            InputQueue.CheckAppend(current.PendingInputs, item, limits);
            token.ThrowIfCancellationRequested();
            conversation.NextPosition = checked(item.Position + 1);
            conversation.Snapshot = current with { PendingInputs = current.PendingInputs.Add(item) };
            return ValueTask.FromResult(item);
        }
    }

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, CancellationToken token) =>
        ClearQueueAsync(threadId, null, token);

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, QueueCondition? condition, CancellationToken token)
    {
        var conversation = _threads[threadId];
        lock (conversation.Gate)
        {
            token.ThrowIfCancellationRequested();
            var current = conversation.Snapshot;
            condition?.Check(current.Thread, current.PendingInputs);
            conversation.Snapshot = current with { PendingInputs = [] };
            return ValueTask.FromResult(current.PendingInputs);
        }
    }

    public ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final,
        QueueMode mode, RunLimits limits, CancellationToken token)
    {
        var conversation = _threads[run.ThreadId];
        lock (conversation.Gate)
        {
            var current = conversation.Snapshot;
            if (current.Thread.Revision != revision || current.Thread.ActiveRunId != run.Id)
                throw new InvalidOperationException("Stale revision or missing lease.");
            token.ThrowIfCancellationRequested();
            var batch = InputQueue.Select(current.PendingInputs, new(mode), true, limits);
            if (batch.IsEmpty)
                return ValueTask.FromResult<InputClaim?>(null);

            InputQueue.CheckBoundary(run, final, current.Invocations.Any(i => i.Result == null));
            var inputs = InputQueue.Messages(batch, run, current.Messages.Length + (final == null ? 0 : 1));
            var remaining = current.PendingInputs.RemoveRange(batch);
            var next = Advance(current, run, revision, final == null ? [] : [final]);
            next = next with { Messages = next.Messages.AddRange(inputs), PendingInputs = remaining };
            token.ThrowIfCancellationRequested();
            conversation.Snapshot = next;
            return ValueTask.FromResult<InputClaim?>(new(next.Thread, run, inputs, remaining));
        }
    }

    public ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long expectedRevision,
        string callId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var conversation = _threads[threadId];
        lock (conversation.Gate)
        {
            var current = conversation.Snapshot;
            if (current.Thread.Revision != expectedRevision || current.Thread.ActiveRunId != runId)
                throw new InvalidOperationException("Stale revision or missing run lease.");

            var index = Outstanding(current.Invocations);
            if (index == current.Invocations.Length || current.Invocations[index].Call.CallId != callId ||
                current.Invocations[index].Status != InvocationStatus.Pending)
                throw new InvalidOperationException("Expected the next pending call.");

            var executing = current.Invocations[index] with
            {
                Status = InvocationStatus.Executing,
                StartedUtc = DateTimeOffset.UtcNow
            };
            var next = current with
            {
                Thread = current.Thread with { Revision = checked(expectedRevision + 1) },
                Invocations = current.Invocations.SetItem(index, executing)
            };
            cancellationToken.ThrowIfCancellationRequested();
            conversation.Snapshot = next;
            return ValueTask.FromResult(next.Thread);
        }
    }

    private static int Outstanding(ImmutableArray<ToolInvocation> calls)
    {
        var index = calls.Length;
        while (index > 0 && calls[index - 1].Result is null)
            index--;
        return index;
    }

    private static ImmutableArray<ToolInvocation> Checkpoint(ThreadSnapshot current, Run run,
        ImmutableArray<AgentMessage> messages)
    {
        var calls = current.Invocations;
        var index = Outstanding(calls);
        var count = current.Runs[^1].ToolCalls;
        foreach (var message in messages)
        {
            if (message.Role == MessageRole.Assistant)
            {
                if (index != calls.Length)
                    throw new ArgumentException("Missing tool result.", nameof(messages));
                foreach (var call in message.Content.OfType<ToolCallBlock>())
                {
                    if (calls.Any(item => item.RunId == run.Id && item.Call.CallId == call.CallId))
                        throw new ArgumentException("Repeated tool call.", nameof(messages));
                    calls = calls.Add(new(run.Id, call, InvocationStatus.Pending, message.CreatedUtc));
                    count++;
                }
                continue;
            }

            foreach (var result in message.Content.Cast<ToolResultBlock>())
            {
                if (index == calls.Length || calls[index].Call.CallId != result.CallId ||
                    calls[index].Call.Name != result.Name)
                    throw new ArgumentException("Unexpected tool result.", nameof(messages));

                var call = calls[index];
                var status = (call.Status, result.IsError) switch
                {
                    (InvocationStatus.Pending, true) => InvocationStatus.Rejected,
                    (InvocationStatus.Executing, false) => InvocationStatus.Succeeded,
                    (InvocationStatus.Executing, true) => InvocationStatus.Uncertain,
                    _ => throw new ArgumentException("Tool did not execute.", nameof(messages))
                };
                calls = calls.SetItem(index, call with { Status = status, Result = result, EndedUtc = message.CreatedUtc });
                index++;
            }
        }
        if (count != run.ToolCalls || (run.Status != RunStatus.Running && index != calls.Length))
            throw new ArgumentException("Invalid tool checkpoint.", nameof(run));
        return calls;
    }

    public ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.IsDefault)
            throw new ArgumentException("Expected an initialized message array.", nameof(messages));

        var conversation = _threads[run.ThreadId];
        lock (conversation.Gate)
        {
            var current = conversation.Snapshot;
            if (current.Thread.Revision != expectedRevision || current.Thread.ActiveRunId != run.Id)
                throw new InvalidOperationException("Stale revision or missing run lease.");

            if (current.LinkedRootId != null && run.Status != RunStatus.Running)
                throw new InvalidOperationException("Linked settlement required.");
            var next = Advance(current, run, expectedRevision, messages);
            cancellationToken.ThrowIfCancellationRequested();
            conversation.Snapshot = next;
            return ValueTask.FromResult(next.Thread);
        }
    }

    private static ThreadSnapshot Advance(ThreadSnapshot current, Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages)
    {
        var owner = current.Runs[^1];
        if (run.DeliveryId != owner.DeliveryId || run.ContinuationOf != owner.ContinuationOf || run.Input != owner.Input || run.ModelCalls < owner.ModelCalls || run.ToolCalls < owner.ToolCalls ||
            run.Status is not (RunStatus.Running or RunStatus.Completed or RunStatus.Failed or
                RunStatus.Cancelled or RunStatus.Interrupted) ||
            (run.Failure is { } failure && (!Enum.IsDefined(failure) || run.Status != RunStatus.Failed)))
            throw new ArgumentException("Invalid run update.", nameof(run));

        long ordinal = current.Messages.Length;
        foreach (var message in messages)
        {
            if (message is null || message.ThreadId != run.ThreadId || message.RunId != run.Id ||
                message.Ordinal != ordinal++ || message.Role == MessageRole.User)
                throw new ArgumentException("Expected consecutive output messages for the active run.", nameof(messages));
        }

        return current with
        {
            Thread = current.Thread with
            {
                Revision = checked(expectedRevision + 1),
                ActiveRunId = run.Status == RunStatus.Running ? run.Id : null
            },
            Runs = current.Runs.SetItem(current.Runs.Length - 1, run),
            Invocations = Checkpoint(current, run, messages),
            Messages = current.Messages.AddRange(messages)
        };
    }
}
