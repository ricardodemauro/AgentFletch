using System.Collections.Immutable;
using System.Text;

namespace AgentFletch;

public enum QueueMode { OneAtATime, All }

public sealed record QueueModes(QueueMode Steering = QueueMode.OneAtATime,
    QueueMode FollowUp = QueueMode.OneAtATime);

public sealed record InputClaim(AgentThread Lease, Run Run, ImmutableArray<AgentMessage> Inputs,
    ImmutableArray<QueuedInput> Remaining);

/// <summary>Compare the observed pending queue and either the exact active lease
/// or an unchanged idle revision inside the mutation transaction. Ordinary model
/// and tool checkpoints can advance the revision of the same active lease.</summary>
public sealed record QueueCondition(AgentThread Thread, ImmutableArray<QueuedInput> Pending)
{
    public void Check(AgentThread current, ImmutableArray<QueuedInput> pending)
    {
        if (current.Id != Thread.Id || current.ActiveRunId != Thread.ActiveRunId ||
            (Thread.ActiveRunId == null && Thread.Revision != current.Revision) ||
            !Pending.SequenceEqual(pending))
            throw new InvalidOperationException("Queue or owner changed.");
    }
}

/// <summary>Queue-only mutations serialize independently of the run revision.
/// Claims advance the run revision and append the exact claimed messages atomically.</summary>
public interface IQueuedAgentStore : IAgentStore
{
    ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, CancellationToken token);

    ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, CancellationToken token);

    ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, QueueCondition condition, CancellationToken token);

    ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, QueueCondition condition, CancellationToken token);

    /// <summary>Start an idle thread from steering first, otherwise follow-up. Null if empty.</summary>
    ValueTask<InputClaim?> StartNextAsync(Guid threadId, long revision, QueueModes modes,
        RunLimits limits, CancellationToken token);

    /// <summary>Claim only steering after a complete batch or together with a final assistant
    /// message. Null leaves both transcript and queue unchanged.</summary>
    ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final,
        QueueMode mode, RunLimits limits, CancellationToken token);
}

public sealed class QueueLimitException() : InvalidOperationException("Pending inputs exceed configured limits.");

/// <summary>Shared validation and FIFO selection for store implementations.</summary>
public static class InputQueue
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static void Validate(string text, RunLimits limits)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > limits.MaxInputChars || Utf8.GetByteCount(text) > limits.MaxInputBytes)
            throw new ArgumentOutOfRangeException(nameof(text));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
    }

    public static void CheckAppend(ImmutableArray<QueuedInput> pending, QueuedInput item, RunLimits limits)
    {
        Validate(item.Text, limits);
        if (!Enum.IsDefined(item.Kind) || item.CommandId?.Length > 256)
            throw new ArgumentException("Invalid kind or command correlation.", nameof(item));
        if (pending.Length >= limits.MaxQueuedInputs || pending.Sum(Size) + Size(item) > limits.MaxQueueBytes)
            throw new InvalidOperationException("Queue capacity exceeded.");
    }

    private static long Size(QueuedInput input) =>
        (long)Utf8.GetByteCount(input.Text) + Utf8.GetByteCount(input.CommandId ?? "");

    public static ImmutableArray<QueuedInput> Select(ImmutableArray<QueuedInput> pending,
        QueueModes modes, bool steeringOnly, RunLimits limits)
    {
        var steering = steeringOnly || pending.Any(i => i.Kind == QueuedInputKind.Steering);
        var kind = steering ? QueuedInputKind.Steering : QueuedInputKind.FollowUp;
        var mode = steering ? modes.Steering : modes.FollowUp;
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(modes));
        var selected = pending.Where(i => i.Kind == kind);
        var batch = (mode == QueueMode.All ? selected : selected.Take(1)).ToImmutableArray();
        // The active owner can have stricter limits than another writer.
        // Reject before mutating either the transcript or queue.
        if (pending.Length > limits.MaxQueuedInputs || pending.Sum(Size) > limits.MaxQueueBytes ||
            batch.Any(input => input.Text.Length > limits.MaxInputChars ||
                Utf8.GetByteCount(input.Text) > limits.MaxInputBytes || string.IsNullOrWhiteSpace(input.Text)))
            throw new QueueLimitException();
        return batch;
    }

    public static void CheckBoundary(Run run, AgentMessage? final, bool outstanding)
    {
        if (run.Status != RunStatus.Running || run.ModelCalls == 0 || outstanding ||
            (final != null && (final.Role != MessageRole.Assistant || final.Content.Any(b => b is ToolCallBlock))))
            throw new InvalidOperationException("Expected a settled assistant turn.");
    }

    public static ImmutableArray<AgentMessage> Messages(ImmutableArray<QueuedInput> batch, Run run, long ordinal) =>
        [.. batch.Select(i => new AgentMessage(run.ThreadId, run.Id, ordinal++, DateTimeOffset.UtcNow,
            MessageRole.User, [new TextBlock(i.Text)]))];
}

internal static class RunAdmission
{
    internal static InputClaim? Prepare(ThreadSnapshot current, Run? run, QueueModes? modes, RunLimits? limits)
    {
        var threadId = current.Thread.Id;
        var pending = current.PendingInputs;
        ImmutableArray<AgentMessage> inputs;
        if (run?.ContinuationOf != null || run?.DeliveryId != null)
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
        var lease = current.Thread with { Revision = checked(current.Thread.Revision + 1), ActiveRunId = run.Id };
        return new(lease, run, inputs, pending);
    }
}
