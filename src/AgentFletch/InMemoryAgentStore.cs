using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace AgentFletch;

/// <summary>Ephemeral conversation history and run leases scoped to this store instance.</summary>
public sealed class InMemoryAgentStore : IAgentStore
{
    private sealed class Conversation(AgentThread thread)
    {
        public readonly Lock Gate = new();
        public ThreadSnapshot Snapshot = new(thread, [], []);
    }

    private readonly ConcurrentDictionary<Guid, Conversation> _threads = new();
    private readonly ConcurrentDictionary<Guid, Guid> _runOwners = new();

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var thread = new AgentThread(Guid.NewGuid(), agentId, 0, null);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_threads.TryAdd(thread.Id, new Conversation(thread)))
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
        if (run.Id == Guid.Empty || run.Status != RunStatus.Created || run.Failure != null ||
            run.ModelCalls != 0 || run.ToolCalls != 0)
            throw new ArgumentException("Expected a new run with a nonempty ID.", nameof(run));

        var conversation = _threads[run.ThreadId];
        lock (conversation.Gate)
        {
            var current = conversation.Snapshot;
            if (current.Thread.Revision != expectedRevision || current.Thread.ActiveRunId != null)
                throw new InvalidOperationException("Stale revision or busy thread.");

            var input = new AgentMessage(run.ThreadId, run.Id, current.Messages.Length,
                DateTimeOffset.UtcNow, MessageRole.User, [new TextBlock(run.Input)]);
            var next = current with
            {
                Thread = current.Thread with { Revision = checked(expectedRevision + 1), ActiveRunId = run.Id },
                Messages = current.Messages.Add(input),
                Runs = current.Runs.Add(run with { Status = RunStatus.Running })
            };

            // Reserve the ID only once the entire snapshot is ready to publish.
            cancellationToken.ThrowIfCancellationRequested();
            if (!_runOwners.TryAdd(run.Id, run.ThreadId))
                throw new InvalidOperationException("Run ID already used.");

            conversation.Snapshot = next;
            return ValueTask.FromResult(next.Thread);
        }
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

            var owner = current.Runs[^1];
            if (run.Input != owner.Input || run.ModelCalls < owner.ModelCalls || run.ToolCalls < owner.ToolCalls ||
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

            var next = current with
            {
                Thread = current.Thread with
                {
                    Revision = checked(expectedRevision + 1),
                    ActiveRunId = run.Status == RunStatus.Running ? run.Id : null
                },
                Runs = current.Runs.SetItem(current.Runs.Length - 1, run),
                Messages = current.Messages.AddRange(messages)
            };
            cancellationToken.ThrowIfCancellationRequested();
            conversation.Snapshot = next;
            return ValueTask.FromResult(next.Thread);
        }
    }
}
