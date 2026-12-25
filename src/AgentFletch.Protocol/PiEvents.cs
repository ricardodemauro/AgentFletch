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
    private enum TurnPhase { Closed, AwaitingAssistant, Streaming, AwaitingResults }
    private TurnPhase _turn;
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
                // A claimed input opens a turn before its guard runs. Close that
                // turn even when dispatch never began. A completed tool turn stays
                // closed and its committed messages pass through unchanged.
                if (end.Result.Run.Status != RunStatus.Completed &&
                    _turn is TurnPhase.AwaitingAssistant or TurnPhase.Streaming)
                {
                    var usage = _turn == TurnPhase.Streaming ? end.Result.Usage : null;
                    if (_turn == TurnPhase.AwaitingAssistant)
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
        if (_turn != TurnPhase.Closed)
            return;
        _turn = TurnPhase.AwaitingAssistant;
        _results.Clear();
        _calls.Clear();
        emit(new { type = "turn_start" });
    }

    private void BeginAssistant()
    {
        BeginTurn();
        _turn = TurnPhase.Streaming;
        _partial = PiMessages.Create(model, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), [], Usage.From(null), "pending");
        emit(new { type = "message_start", message = _partial });
    }

    private void Update(object assistantMessageEvent, Usage usage) =>
        emit(new { type = "message_update", usage, assistantMessageEvent });

    private void Text(TextDelta delta)
    {
        var usage = Usage.From(delta.Usage);
        if (_text.Length == 0)
            Update(new { type = "text_start", delta.ContentIndex }, usage);
        _text.Append(delta.Text);
        Update(new { type = "text_delta", delta.ContentIndex, delta = delta.Text }, usage);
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
            }
        }
        _deferred.Clear();
        _partial = null;
        _assistant = message;
        _turn = TurnPhase.AwaitingResults;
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
        _turn = TurnPhase.Closed;
    }

    private void Complete(object message)
    {
        if (message is not Assistant)
            emit(new { type = "message_start", message });
        _messages.Add(message);
        emit(new { type = "message_end", message });
    }
}
