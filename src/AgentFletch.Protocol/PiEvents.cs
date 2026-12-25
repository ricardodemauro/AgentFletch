using System.Text;

namespace AgentFletch.Protocol;

// One episode can contain multiple runs and each run can span multiple turns.
internal sealed class PiEvents(PiModel model, Action<object> emit)
{
    private readonly List<object> _messages = [];
    private readonly List<ToolResult> _results = [];
    private readonly StringBuilder _text = new();
    private readonly List<TextDelta> _deferred = [];
    private readonly Dictionary<string, ToolCallBlock> _calls = [];
    private Assistant? _assistant;
    private Assistant? _partial;
    private string? _executing;
    private bool _turn;
    private char? _highSurrogate;
    public bool Aborted { get; private set; }

    public void Handle(AgentEvent item, AgentMessage? initial, bool dispatched)
    {
        switch (item)
        {
            case RunStarted:
                _messages.Clear();
                emit(new { type = "agent_start" });
                BeginTurn();
                if (initial != null)
                    Complete(PiMessages.Map(model, initial).Single());
                break;
            case MessageStarted:
                BeginAssistant();
                break;
            case TextDelta delta:
                // A preceding call may be rewritten by middleware. Publish it only
                // after commit, then release subsequent deltas in block order.
                if (delta.ContentIndex != 0)
                    _deferred.Add(delta);
                else
                    Text(delta);
                break;
            case MessageEnded ended:
                foreach (var message in PiMessages.Map(model, ended.Message, ended.Usage))
                {
                    if (message is Assistant assistant)
                        FinishAssistant(assistant with { Timestamp = _partial!.Timestamp }, ended.Message);
                    else if (message is ToolResult result)
                        FinishTool(result);
                    else
                    {
                        BeginTurn();
                        Complete(message);
                    }
                }
                break;
            case ToolStarted start when dispatched:
                var call = _calls[start.CallId];
                _executing = call.CallId;
                emit(new { type = "tool_execution_start", toolCallId = call.CallId, toolName = call.Name, args = call.Arguments });
                break;
            case RunEnded end:
                Aborted = end.Result.Run.Status == RunStatus.Cancelled;
                if (end.Result.Run.Status != RunStatus.Completed)
                {
                    var usage = _partial == null ? null : end.Result.Usage;
                    if (_partial == null)
                        BeginAssistant();
                    var error = Aborted ? "Operation aborted." : "Run failed.";
                    var failed = _partial! with
                    {
                        StopReason = Aborted ? "aborted" : "error",
                        ErrorMessage = error,
                        Usage = Usage.From(usage),
                        Content = _text.Length == 0 ? [] : [PiMessages.Block(new TextBlock(_text.ToString()))]
                    };
                    FinishAssistant(failed, null);
                }
                emit(new { type = "agent_end", messages = _messages, willRetry = false });
                break;
        }
    }

    private void BeginTurn()
    {
        if (_turn)
            return;
        _turn = true;
        _results.Clear();
        _calls.Clear();
        emit(new { type = "turn_start" });
    }

    private void BeginAssistant()
    {
        BeginTurn();
        _partial = PiMessages.Create(model, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), [], Usage.From(null), "pending");
        emit(new { type = "message_start", message = _partial });
    }

    private void Update(object assistantMessageEvent, Usage usage) =>
        emit(new { type = "message_update", usage, assistantMessageEvent });

    private void Text(TextDelta delta)
    {
        // The provider may split a Unicode scalar across .NET strings. JSON must
        // never encode either half in isolation. The runner counts raw code units.
        var text = _highSurrogate is char high ? high + delta.Text : delta.Text;
        _highSurrogate = null;
        if (char.IsHighSurrogate(text[^1]))
        {
            _highSurrogate = text[^1];
            text = text[..^1];
        }
        if (text.Length == 0)
            return;
        var usage = Usage.From(delta.Usage);
        if (_text.Length == 0)
            Update(new { type = "text_start", delta.ContentIndex }, usage);
        _text.Append(text);
        Update(new { type = "text_delta", delta.ContentIndex, delta = text }, usage);
    }

    private void FinishAssistant(Assistant message, AgentMessage? committed)
    {
        var remaining = _deferred.ToLookup(d => d.ContentIndex);
        for (int i = 0; i < message.Content.Length; i++)
        {
            if (committed?.Content[i] is ToolCallBlock call)
            {
                _calls.Add(call.CallId, call);
                Update(new { type = "toolcall_start", contentIndex = i, id = call.CallId, toolName = call.Name }, message.Usage);
                Update(new { type = "toolcall_delta", contentIndex = i, delta = call.Arguments.GetRawText() }, message.Usage);
                Update(new { type = "toolcall_end", contentIndex = i, toolCall = message.Content[i] }, message.Usage);
            }
            else
            {
                foreach (var delta in remaining[i])
                    Text(delta);
                Update(new { type = "text_end", contentIndex = i, content = _text.ToString() }, message.Usage);
                _text.Clear();
                _highSurrogate = null;
            }
        }
        _highSurrogate = null;
        _deferred.Clear();
        _partial = null;
        _assistant = message;
        Complete(message);
        EndIfComplete();
    }

    private void FinishTool(ToolResult message)
    {
        if (_executing == message.ToolCallId)
        {
            _executing = null;
            emit(new
            {
                type = "tool_execution_end",
                message.ToolCallId,
                message.ToolName,
                result = new { message.Content, message.Details },
                message.IsError
            });
        }
        _results.Add(message);
        Complete(message);
        EndIfComplete();
    }

    private void EndIfComplete()
    {
        if (_results.Count != _calls.Count)
            return;
        emit(new { type = "turn_end", message = _assistant, toolResults = _results });
        _turn = false;
    }

    private void Complete(object message)
    {
        if (message is not Assistant)
            emit(new { type = "message_start", message });
        _messages.Add(message);
        emit(new { type = "message_end", message });
    }
}
