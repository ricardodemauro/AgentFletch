using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

[assembly: InternalsVisibleTo("AgentFletch.Storage.Sqlite")]
[assembly: InternalsVisibleTo("AgentFletch.TaskFixture")]
[assembly: InternalsVisibleTo("AgentFletch.PostgreSqlTests")]

namespace AgentFletch;

public sealed record TaskRunObservation(Guid RootId, Guid ThreadId, Guid RunId, Guid OwnerNonce,
    long Version, long ChangeSequence, long Revision, RunStatus Status, Guid? DeliveryId,
    ImmutableArray<ToolInvocation> Invocations);

internal sealed record TaskOwner(Guid Thread, Guid Nonce, Guid Episode, long Revision, bool AtQueueCap);
internal sealed record TaskView(TaskImage Image, ImmutableDictionary<Guid, ThreadSnapshot> Threads);
internal sealed record TaskClearance(Guid RunId, string ObservationDigest);
// Retain the provider's exact proof without retaining the exception or
// introducing provider types into the runner. False means proven absence.
internal sealed record TaskWriteProof(Guid Operation, Func<CancellationToken, ValueTask<bool>> Verify);
internal interface ITaskWriteFailure
{
    TaskWriteProof? Unresolved { get; }
}

internal sealed class DispatchStoppedException : InvalidOperationException;

// Durable adapters receive data only. A conflict means that no changes were made.
// Evidence is queried on an independent connection after a failed write.
internal interface IPersistentTaskStore : IDelegationTaskStore
{
    ValueTask<bool> OperationUsedAsync(Guid operation, CancellationToken token);
    ValueTask<long> SequenceAsync(Guid root, CancellationToken token);
    ValueTask<TaskView> ReadViewAsync(Guid root, CancellationToken token);
    ValueTask<bool> ApplyAsync(TaskChange change, CancellationToken token);
    ValueTask<bool> ProveAsync(TaskChange change);
    ValueTask<bool> ForeignAsync(Guid root, Guid id, CancellationToken token);
    ValueTask<ImmutableHashSet<Guid>> StoppedAsync(Guid root, CancellationToken token);
}

internal static class TaskEvidence
{
    public static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    public static TaskRunObservation Observe(Guid root, TaskImage image, ThreadSnapshot snapshot, Guid id)
    {
        var run = snapshot.Runs.Single(r => r.Id == id);
        var owner = image.Owners[id];
        return new(root, owner.Thread, id, owner.Nonce, image.Version, image.Sequence, owner.Revision,
            run.Status, run.DeliveryId, [.. snapshot.Invocations.Where(c => c.RunId == id)]);
    }
}
