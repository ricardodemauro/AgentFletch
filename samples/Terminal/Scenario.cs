using System.Text.Json;
using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.Protocol;
using Microsoft.Extensions.AI;

// Only the HTTP fixture chooses responses. Neither client nor host scripts Pi events.
internal sealed class Scenario
{
    private ResponseGate? _gate;

    public void Release() => Volatile.Read(ref _gate)?.Release();

    public Step Route(JsonElement messages)
    {
        var history = messages.EnumerateArray().ToArray();
        var last = history[^1];
        var text = last.GetProperty("content").GetString();
        if (last.GetProperty("role").ValueEquals("tool"))
            return new(Reply.Text, FirstText: "Tool returned ", LastText: text!, PauseMs: 650);

        switch (text)
        {
            case "lookup Lima":
                return new(Reply.Tool);
            case "write":
            case "deny":
            case "interrupt":
                return new(Reply.Tool, Tool: text);
            case "recall":
                var found = history.Any(m => m.GetProperty("role").ValueEquals("tool") &&
                    m.GetProperty("content").ValueEquals("\"Peru\""));
                return new(Reply.Text, FirstText: "Earlier lookup ", LastText: found ? "found Peru" : "missing", PauseMs: 500);
            case "slow":
                var gate = new ResponseGate();
                Volatile.Write(ref _gate, gate);
                return new(Reply.Text, AfterFirstDelta: gate, FirstText: "Waiting for /release or /abort\n", LastText: "Resumed");
            case "429": return new(Reply.RateLimit);
            case "500": return new(Reply.Error);
            case "truncate": return new(Reply.Truncated);
            default: return new(Reply.Text, PauseMs: 400);
        }
    }

    public static PiDispatcher Host(IQueuedAgentStore store, IChatClient model, string directory)
    {
        var agent = new AgentDefinition("terminal", "", model,
            [new Lookup(), new Note(directory, "write"), new Note(directory, "deny"), new Note(directory, "interrupt")],
            limits: new(6, 3, TimeSpan.FromSeconds(20), maxInputChars: 512, maxContextBytes: 32000),
            middleware: new(tool: [(context, next, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (context.Call.Name != "deny")
                    next();
                return default;
            }]));
        return new(store, agent, new("openai-completions", "fixture", ChatServer.Model));
    }
}

internal sealed record Query(string City);

internal sealed class Lookup : ITool<Query, string>
{
    public string Name => "lookup";
    public string Description => "Look up a country.";
    public ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(input.City == "Lima" ? "Peru" : "unknown");
    }
}

internal sealed class Note(string directory, string name) : ITool<Query, string>
{
    public string Name => name;
    public string Description => "Append a disposable city note.";

    public async ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.AppendAllText(Path.Combine(directory, $"{context.ThreadId}.notes.txt"), $"{Name} {input.City}\n");
        if (Name == "interrupt")
            await Task.Delay(Timeout.Infinite, cancellationToken);
        return "saved";
    }
}
