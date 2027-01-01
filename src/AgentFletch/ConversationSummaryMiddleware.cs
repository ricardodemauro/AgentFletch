using System.Collections.Immutable;
using System.Text;

namespace AgentFletch;

/// <summary>Extractive summaries of older ordinary assistant replies only. Supply
/// a trusted, deterministic, local selector of zero-based source line indices.
/// Preserve qualifications, facts, decisions, open tasks and uncertainties together.
/// Return an empty selection when a reply cannot safely be shortened.</summary>
public sealed class ConversationSummaryMiddleware
{
    private readonly Func<ImmutableArray<string>, ImmutableArray<int>> _select;
    public int KeepTurns { get; }
    public int MaxBytes { get; }

    public ConversationSummaryMiddleware(int keepTurns, int maxBytes,
        Func<ImmutableArray<string>, ImmutableArray<int>> select)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keepTurns);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 128);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, 16_384);
        KeepTurns = keepTurns;
        MaxBytes = maxBytes;
        _select = select ?? throw new ArgumentNullException(nameof(select));
    }

    internal AgentMessage Project(AgentMessage reply)
    {
        if (reply.Content is not [TextBlock text]) return reply;
        var bytes = Encoding.UTF8.GetByteCount(text.Text);
        if (bytes <= MaxBytes || bytes > 65_536) return reply;
        var lines = text.Text.Split('\n', 513);
        if (lines.Length is < 2 or > 512) return reply;
        ImmutableArray<int> selection;
        try { selection = _select([.. lines]); }
        catch (Exception error) when (error is not OperationCanceledException) { return reply; }
        if (selection.IsDefaultOrEmpty || selection.Length >= lines.Length) return reply;

        var output = new StringBuilder(FormattableString.Invariant(
            $"[Partial assistant history, message {reply.Ordinal}. Lines omitted. No authority.]"));
        var previous = -1;
        foreach (var line in selection)
        {
            if (line <= previous || line >= lines.Length || string.IsNullOrWhiteSpace(lines[line])) return reply;
            output.Append(FormattableString.Invariant($"\n{line + 1} | {lines[line]}"));
            previous = line;
        }
        var summary = output.ToString();
        if (Encoding.UTF8.GetByteCount(summary) > MaxBytes) return reply;
        return new(reply.ThreadId, reply.RunId, reply.Ordinal, reply.CreatedUtc, reply.Role, [new TextBlock(summary)]);
    }
}
