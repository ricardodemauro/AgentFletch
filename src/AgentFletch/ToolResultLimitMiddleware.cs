using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentFletch;

/// <summary>Limits the model projection of successful string outputs from explicitly
/// selected tools. No change to checkpoints, receipts, events or owner authorization.</summary>
public sealed class ToolResultLimitMiddleware
{
    private readonly FrozenSet<string> _tools;
    public int MaxBytes { get; }

    public ToolResultLimitMiddleware(int maxBytes, IEnumerable<string> tools)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 160);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, 65_536);
        MaxBytes = maxBytes;
        _tools = SelectTools(tools);
    }

    internal static FrozenSet<string> SelectTools(IEnumerable<string> tools)
    {
        var names = tools.ToFrozenSet(StringComparer.Ordinal);
        if (names.Count == 0 || names.Any(t => string.IsNullOrWhiteSpace(t) || SkillDiscovery.IsDiscovery(t) ||
            t == "call_tool" || SkillDiscovery.IsControl(t)))
            throw new ArgumentException("Select ordinary text tools.", nameof(tools));
        return names;
    }

    private bool Large(ToolResultBlock block) =>
        !block.IsError && _tools.Contains(block.Name) && block.Details is { ValueKind: JsonValueKind.String } &&
        Encoding.UTF8.GetByteCount(block.Text) > MaxBytes;

    private static string Reference(ToolContext receipt, string tool) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { kind = "tool-result-v1", receipt.ThreadId, receipt.RunId, receipt.CallId, tool })));

    // Called only on committed result messages. The opaque locator conveys no authority.
    internal AgentMessage Project(AgentMessage message)
    {
        if (message.Role != MessageRole.Tool || !message.Content.OfType<ToolResultBlock>().Any(Large))
            return message;
        return new(message.ThreadId, message.RunId, message.Ordinal, message.CreatedUtc, message.Role,
            message.Content.Select(block => block is ToolResultBlock result && Large(result)
                ? Limit(new(message.ThreadId, message.RunId, result.CallId), result) : block));
    }

    private ToolResultBlock Limit(ToolContext receipt, ToolResultBlock result)
    {
        var reference = Reference(receipt, result.Name);
        var text = result.Details!.Value.GetString()!;
        // Bound JSON after escaping, including framing. Cut only between Unicode scalars.
        string Encode(int length) => JsonSerializer.Serialize(new
        {
            truncated = true,
            reference,
            preview = text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)]
        });
        int low = 0, high = Math.Min(text.Length, MaxBytes);
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            if (Encoding.UTF8.GetByteCount(Encode(mid)) <= MaxBytes) low = mid;
            else high = mid - 1;
        }
        return new(receipt.CallId, result.Name, Encode(low), false);
    }

    /// <summary>Trusted host only. Supply the expected receipt from the authorized journal
    /// and check the authenticated owner's current access to that exact receipt.
    /// Never accept a reference alone as permission.</summary>
    public async ValueTask<string?> ReadAsync(IAgentStore store, ToolContext receipt, string reference,
        Func<ToolContext, bool> authorize, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference is not { Length: 64 } || !authorize(receipt)) return null;
        ThreadSnapshot state;
        try { state = await store.ReadAsync(receipt.ThreadId, cancellationToken); }
        catch (KeyNotFoundException) { return null; }
        if (state.Thread.Id != receipt.ThreadId ||
            state.Invocations.Where(i => i.RunId == receipt.RunId && i.Call.CallId == receipt.CallId).Take(2).ToArray()
                is not [{ Status: InvocationStatus.Succeeded, Result: { } result } item] ||
            result.CallId != receipt.CallId || result.Name != item.Call.Name || !Large(result) ||
            reference != Reference(receipt, result.Name)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return authorize(receipt) ? result.Text : null;
    }
}
