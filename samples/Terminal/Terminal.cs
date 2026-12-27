using System.Text.Json;
using AgentFletch;
using AgentFletch.ChatFixture;

internal sealed class Terminal(IAgentStore store, ThreadSnapshot initial, Scenario scenario, ChatServer? server, bool trace)
{
    private bool _busy;
    private int _seen = initial.Runs.Length;
    private bool _uncertain = initial.Invocations.Any(i => i.Status == InvocationStatus.Uncertain);

    public async Task RunAsync(Func<Task<string>> receive, Func<string, Task> send)
    {
        if (initial.Runs.LastOrDefault() is { } last)
            Console.WriteLine($"SQLite   reopened {initial.Runs.Length} runs, last {last.Status} {last.Failure}".TrimEnd());
        if (_uncertain)
            Warn();
        var pending = new Dictionary<string, string>();
        int serial = 0;
        async Task Send(string type, string? message = null)
        {
            var id = (++serial).ToString();
            pending.Add(id, type);
            await send(message == null ? JsonSerializer.Serialize(new { id, type }) :
                JsonSerializer.Serialize(new { id, type, message }));
        }

        await Send("get_state");
        var incoming = receive();
        var input = Task.Run(Console.ReadLine);
        while (true)
        {
            if (await Task.WhenAny((Task)incoming, input) == incoming)
            {
                var line = await incoming;
                if (trace)
                    Console.Error.WriteLine(line);
                var item = JsonElement.Parse(line);
                if (item.GetProperty("type").ValueEquals("response"))
                {
                    if (!pending.Remove(item.GetProperty("id").GetString()!, out var command) ||
                        !item.GetProperty("command").ValueEquals(command))
                        throw new InvalidDataException();
                    Response(command, item);
                }
                else
                    await EventAsync(item);
                incoming = receive();
                continue;
            }
            var entry = await input;
            if (entry == null || entry == "/quit")
            {
                if (entry == null || (!_busy && pending.Count == 0))
                    return;
                Console.WriteLine("Wait for settlement or /abort first.");
            }
            else if (entry.Length > 512 || entry.Any(char.IsControl) || pending.Count >= 16)
                Console.WriteLine("Input too long, invalid or busy.");
            else if (!string.IsNullOrWhiteSpace(entry))
            {
                switch (entry.Split(' ', 2))
                {
                    case ["/release"]: scenario.Release(); break;
                    case ["/state"]: await Send("get_state"); break;
                    case ["/history"]: await Send("get_messages"); break;
                    case ["/clear"]: await Send("clear_queue"); break;
                    case ["/abort"]: await Send("abort"); break;
                    case ["/steer", var text]: await Send("steer", text); break;
                    case ["/follow", var follow]: await Send("follow_up", follow); break;
                    default:
                        if (entry.StartsWith('/'))
                            Console.WriteLine("Unknown command.");
                        else if (_uncertain)
                            Warn();
                        else
                            await Send("prompt", entry);
                        break;
                }
            }
            input = Task.Run(Console.ReadLine);
        }
    }

    private static void Warn() => Console.WriteLine("Uncertain effect. Inspect notes before continuing in a new thread. No replay.");

    private void Response(string command, JsonElement reply)
    {
        if (!reply.GetProperty("success").GetBoolean())
        {
            Console.WriteLine($"{command} rejected: {reply.GetProperty("error")}");
            return;
        }
        reply.TryGetProperty("data", out var data);
        switch (command)
        {
            case "get_state":
                Console.WriteLine($"State   messages={data.GetProperty("messageCount")} pending={data.GetProperty("pendingMessageCount")} active={data.GetProperty("isStreaming")}");
                break;
            case "get_messages":
                foreach (var m in data.GetProperty("messages").EnumerateArray())
                    Console.WriteLine($"  {m.GetProperty("role"),-12} {Content(m)}");
                Console.WriteLine("End history");
                break;
            default:
                _busy |= command == "prompt";
                Console.WriteLine(data.ValueKind == JsonValueKind.Undefined ? $"{command} OK" : $"{command} OK {data}");
                break;
        }
    }

    private static string Content(JsonElement message) => string.Join("", message.GetProperty("content").EnumerateArray()
        .Select(block => block.TryGetProperty("text", out var text) ? text.ToString() :
            $"{block.GetProperty("name")} {block.GetProperty("arguments")}"));

    private async Task EventAsync(JsonElement item)
    {
        switch (item.GetProperty("type").GetString())
        {
            case "message_update":
                var update = item.GetProperty("assistantMessageEvent");
                switch (update.GetProperty("type").GetString())
                {
                    case "text_start": Console.Write("Assistant   "); break;
                    case "text_delta": Console.Write(update.GetProperty("delta")); break;
                    case "text_end": Console.WriteLine(); break;
                }
                break;
            case "message_end":
                var message = item.GetProperty("message");
                if (message.TryGetProperty("errorMessage", out var error) && error.ValueKind == JsonValueKind.String)
                    Console.WriteLine(error);
                if (message.GetProperty("role").ValueEquals("toolResult") && message.GetProperty("isError").GetBoolean())
                    Console.WriteLine($"Tool error {message.GetProperty("toolCallId")} {Content(message)}");
                break;
            case "tool_execution_start":
                Console.WriteLine($"Tool start  {item.GetProperty("toolName")} {item.GetProperty("toolCallId")} {item.GetProperty("args")}");
                break;
            case "tool_execution_end":
                Console.WriteLine($"Tool end    {item.GetProperty("toolName")} {item.GetProperty("toolCallId")} {Content(item.GetProperty("result"))}");
                break;
            case "agent_settled":
                var state = await store.ReadAsync(initial.Thread.Id, default);
                if (state.Thread.ActiveRunId != null || state.Runs.Length <= _seen)
                    throw new InvalidDataException();
                foreach (var run in state.Runs.Skip(_seen))
                {
                    Console.WriteLine($"SQLite   {run.Status} {run.Failure} model={run.ModelCalls} tools={run.ToolCalls}");
                    foreach (var call in state.Invocations.Where(i => i.RunId == run.Id))
                        Console.WriteLine($"         {call.Call.Name} {call.Status}");
                }
                _seen = state.Runs.Length;
                _uncertain = state.Invocations.Any(i => i.Status == InvocationStatus.Uncertain);
                if (_uncertain)
                    Warn();
                _busy = false;
                Console.WriteLine($"Idle   messages={state.Messages.Length} pending={state.PendingInputs.Length} requests={server?.Requests.Length.ToString() ?? "external"}");
                break;
        }
    }
}
