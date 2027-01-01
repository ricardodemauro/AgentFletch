using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace AgentFletch;

// Accumulate one response. Only the runner, after clean enumeration and disposal,
// can promote these provisional blocks to a transcript and invoke tools.
internal sealed class AssistantResponse(int remainingChars, int remainingCalls, HashSet<string> seen, SensitiveDataMiddleware? guard)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private ChatFinishReason? _finish;
    private char? _highSurrogate;
    private readonly StringBuilder _text = new();
    private readonly List<MessageBlock> _blocks = [];
    public List<string> ProposedIds { get; } = [];
    public int Characters { get; private set; }
    public TokenUsage? Usage { get; private set; }
    public RunFailure Failure { get; private set; } = RunFailure.Model;

    public async ValueTask AppendAsync(ChatResponseUpdate update, Guid runId,
        ChannelWriter<AgentEvent> events, CancellationToken stop)
    {
        if (update.Role is { } role && role != ChatRole.Assistant)
            throw new InvalidDataException();

        foreach (var content in update.Contents)
        {
            switch (content)
            {
                case TextContent part when part.Text.Length == 0:
                case TextReasoningContent:
                    break;
                case TextContent part when _finish is null:
                    if (part.Text.Length > remainingChars - Characters)
                    {
                        Failure = RunFailure.Limit;
                        throw new InvalidDataException();
                    }
                    Characters += part.Text.Length;
                    // Charge raw UTF-16 units once. Hold at most one trailing high
                    // surrogate and publish only complete, strictly valid scalars.
                    var text = _highSurrogate is char high ? high + part.Text : part.Text;
                    _highSurrogate = null;
                    if (char.IsHighSurrogate(text[^1]))
                    {
                        _highSurrogate = text[^1];
                        text = text[..^1];
                    }
                    if (text.Length == 0)
                        break;
                    StrictUtf8.GetByteCount(text);
                    _text.Append(text);
                    if (guard == null) await events.WriteAsync(new TextDelta(runId, text) { ContentIndex = _blocks.Count, Usage = Usage }, stop);
                    break;
                // Some adapters emit assembled calls after a tool finish and usage,
                // repeating the same finish reason on the assembled update.
                case FunctionCallContent call when _finish is null ||
                    (_finish == ChatFinishReason.ToolCalls && update.FinishReason == _finish):
                    if (string.IsNullOrWhiteSpace(call.CallId) || call.CallId.Length > 1024 ||
                        call.CallId.Any(char.IsControl) || !seen.Add(call.CallId))
                        throw new InvalidDataException();
                    // Never checkpoint identifiers a UTF-8 store would replace.
                    StrictUtf8.GetByteCount(call.CallId);
                    ProposedIds.Add(call.CallId);
                    if (ProposedIds.Count > remainingCalls)
                    {
                        Failure = RunFailure.Limit;
                        throw new InvalidDataException();
                    }
                    if (call.Exception != null || call.InformationalOnly || call.Arguments is null ||
                        string.IsNullOrWhiteSpace(call.Name) || call.Name.Length > 64)
                        throw new InvalidDataException();
                    StrictUtf8.GetByteCount(call.Name);
                    FlushText();
                    _blocks.Add(new ToolCallBlock(call.CallId, call.Name,
                        ToolDescriptor.SnapshotArguments(call.Arguments, stop)));
                    break;
                case UsageContent counts:
                    var details = counts.Details;
                    Usage = new(details.InputTokenCount ?? Usage?.InputTokens,
                        details.OutputTokenCount ?? Usage?.OutputTokens,
                        details.TotalTokenCount ?? Usage?.TotalTokens);
                    break;
                default:
                    throw new InvalidDataException();
            }
        }
        if (update.FinishReason is { } reason)
        {
            if (_finish != null && _finish != reason)
                throw new InvalidDataException();
            _finish = reason;
        }
    }

    public IReadOnlyList<MessageBlock> Finish()
    {
        FlushText();
        var expected = ProposedIds.Count == 0 ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls;
        if (_finish != expected || _blocks.Count == 0)
            throw new InvalidDataException();
        if (guard != null && _blocks.Any(b => b switch
            {
                TextBlock text => !guard.Allowed(text.Text),
                ToolCallBlock call => !guard.Allowed(call),
                _ => true
            }))
        {
            Failure = RunFailure.Rejected;
            throw new InvalidDataException();
        }
        return _blocks;
    }

    private void FlushText()
    {
        // Every appended fragment was validated. A half pair cannot cross
        // a tool call or survive the end of the logical text block.
        if (_highSurrogate != null)
            throw new InvalidDataException();
        if (_text.Length == 0)
            return;
        _blocks.Add(new TextBlock(_text.ToString()));
        _text.Clear();
    }
}
