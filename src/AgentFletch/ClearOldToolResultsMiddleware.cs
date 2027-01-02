using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace AgentFletch;

/// <summary>Omit older replaceable string results from model context. The trigger is
/// an estimate of the selected historical result payloads, not provider usage.</summary>
public sealed class ClearOldToolResultsMiddleware
{
    private readonly FrozenSet<string> _tools;
    public int TriggerTokens { get; }
    public int Keep { get; }

    public ClearOldToolResultsMiddleware(int triggerTokens, int keep, IEnumerable<string> tools)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(triggerTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keep);
        TriggerTokens = triggerTokens;
        Keep = keep;
        _tools = ToolResultLimitMiddleware.SelectTools(tools);
    }

    internal HashSet<(Guid, string)> Select(ThreadSnapshot snapshot, HandoffHistory? frames)
    {
        var completed = snapshot.Runs.Where(r => r.Status == RunStatus.Completed &&
            (frames == null || frames.Active.Runs.Contains(r.Id))).Select(r => r.Id).ToHashSet();
        var paired = snapshot.Invocations.Where(i => completed.Contains(i.RunId) &&
            i.Status == InvocationStatus.Succeeded && _tools.Contains(i.Call.Name) &&
            i.Result is { IsError: false, Details.ValueKind: JsonValueKind.String } result &&
            result.CallId == i.Call.CallId && result.Name == i.Call.Name)
            .Select(i => (i.RunId, i.Call.CallId)).ToHashSet();

        // Journal order is authoritative even when several receipts share a timestamp.
        long bytes = 0;
        int seen = 0;
        HashSet<(Guid, string)> old = [];
        foreach (var message in snapshot.Messages.Reverse())
        {
            if (message.Role != MessageRole.Tool || !completed.Contains(message.RunId)) continue;
            foreach (var result in message.Content.OfType<ToolResultBlock>().Reverse())
            {
                var key = (message.RunId, result.CallId);
                if (!paired.Contains(key)) continue;
                var size = Encoding.UTF8.GetByteCount(result.Text);
                bytes += size;
                if (++seen > Keep && size > Omitted.Length)
                    old.Add(key);
            }
        }
        return bytes > 4L * TriggerTokens ? old : [];
    }

    private const string Omitted = "{\"olderResultOmitted\":true}";

    internal static AgentMessage Project(AgentMessage message, HashSet<(Guid, string)> old)
    {
        bool Clear(ToolResultBlock result) => old.Contains((message.RunId, result.CallId));
        if (message.Role != MessageRole.Tool || !message.Content.OfType<ToolResultBlock>().Any(Clear))
            return message;
        return new(message.ThreadId, message.RunId, message.Ordinal, message.CreatedUtc, message.Role,
            message.Content.Select(block => block is ToolResultBlock result && Clear(result)
                ? new ToolResultBlock(result.CallId, result.Name, Omitted, false) : block));
    }
}
