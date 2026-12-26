using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("AgentFletch.Storage.Sqlite")]

namespace AgentFletch;

public sealed record HandoffRoute(string SourceId, string TargetId,
    int MaxHistoryExchanges = 2, int DefaultHistoryExchanges = 2);

public sealed record HandoffChange(Guid RunId, string CallId, string FromId, string ToId,
    bool IsReturn, ImmutableArray<long> SharedUserOrdinals,
    int RemainingSwitches, int RemainingQueuedRuns);

public sealed record HandoffState(string RootId, ImmutableArray<HandoffChange> Changes,
    HandoffChange? Pending);

public interface IHandoffStore : IQueuedAgentStore
{
    ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token);

    /// <summary>Publish owner, reservation and terminal source together. Null leaves the lease intact on queue conflict.</summary>
    ValueTask<AgentThread?> TryCommitHandoffAsync(Run completed, long expectedRevision,
        HandoffChange change, CancellationToken token);

    /// <summary>Consume exactly one reservation without appending human input. Null means already consumed.</summary>
    ValueTask<InputClaim?> TryStartContinuationAsync(Guid threadId, Guid sourceRunId,
        long expectedRevision, CancellationToken token);
}

internal sealed record HandoffBrief(string Objective, string RelevantContext, string PriorDecisions,
    string Constraints, string ExpectedResult);

internal sealed record TransferArguments(string TargetId, HandoffBrief Brief, int HistoryExchanges = 0);
internal sealed record ReturnArguments(HandoffBrief Brief);
internal sealed record HandoffRequest(bool Requested);

internal sealed class HandoffTool<T>(string name, string description) : ITool<T, HandoffRequest>
{
    public string Name => name;
    public string Description => description;
    public ValueTask<HandoffRequest> ExecuteAsync(T input, ToolContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new HandoffRequest(true));
}

internal sealed record HandoffInput(string Text, string? Target, int? Count)
{
    public const string Push = "transfer_to_agent";
    public const string Pop = "return_to_agent";

    public static HandoffInput Read(ToolCallBlock call)
    {
        var args = call.Arguments;
        var json = ToolDescriptor.Json;
        var transfer = call.Name == Push ? args.Deserialize<TransferArguments>(json) : null;
        var brief = transfer?.Brief ?? (call.Name == Pop ? args.Deserialize<ReturnArguments>(json)?.Brief : null);
        if (brief == null || string.IsNullOrWhiteSpace(brief.Objective) ||
            string.IsNullOrWhiteSpace(brief.RelevantContext) || string.IsNullOrWhiteSpace(brief.PriorDecisions) ||
            string.IsNullOrWhiteSpace(brief.Constraints) || string.IsNullOrWhiteSpace(brief.ExpectedResult) ||
            transfer != null && (string.IsNullOrWhiteSpace(transfer.TargetId) || transfer.HistoryExchanges < 0))
            throw new ArgumentException("Invalid handoff arguments.");
        return new(JsonSerializer.Serialize(brief, json), transfer?.TargetId,
            args.TryGetProperty("historyExchanges", out _) ? transfer?.HistoryExchanges : null);
    }
}
