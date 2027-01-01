using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;

namespace AgentFletch;

/// <summary>Trusted host evidence for a single owner-confirmed operation.
/// Never bind this record from a model argument or accept an unverified digest.</summary>
public sealed record ToolApproval(string Owner, string Revision, string AgentId, ToolContext Receipt,
    string Name, string ArgumentsDigest)
{
    public static ToolApproval For(string owner, string revision, string agentId, ToolCallContext approved)
    {
        if (approved.Call.CallId != approved.Tool.CallId)
            throw new ArgumentException("Mismatched receipt.", nameof(approved));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(approved.Call.Arguments.GetRawText()));
        return new(owner, revision, agentId, approved.Tool, approved.Call.Name, Convert.ToHexStringLower(digest));
    }
}

/// <summary>Require a current, single-operation owner approval for selected native names.
/// Lookup must verify ownership and current grant validity independently of model input.</summary>
public sealed class ToolPolicyMiddleware
{
    private readonly FrozenSet<string> _tools;
    private readonly Func<ToolContext, ToolApproval?> _lookup;

    public ToolPolicyMiddleware(IEnumerable<string> tools, Func<ToolContext, ToolApproval?> lookup)
    {
        _tools = tools.ToFrozenSet(StringComparer.Ordinal);
        if (_tools.Count == 0 || _tools.Any(t => string.IsNullOrWhiteSpace(t) || t == "call_tool"))
            throw new ArgumentException("Select effective native tool names.", nameof(tools));
        _lookup = lookup ?? throw new ArgumentNullException(nameof(lookup));
    }

    internal bool Allows(string agentId, ToolContext context, ToolCallBlock call, ref ToolApproval? captured)
    {
        if (!_tools.Contains(call.Name)) return true;
        var current = _lookup(context);
        if (current == null || string.IsNullOrWhiteSpace(current.Owner) || string.IsNullOrWhiteSpace(current.Revision) ||
            current != ToolApproval.For(current.Owner, current.Revision, agentId, new(context, call))) return false;
        captured ??= current;
        return captured == current;
    }
}
