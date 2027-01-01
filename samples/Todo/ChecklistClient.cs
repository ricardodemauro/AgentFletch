using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.Todo;
using Microsoft.Extensions.AI;

// Deterministic local model for both the packaged CLI and web demo.
// The host supplies the authorized list per call, independent of trimmed history.
internal sealed class ChecklistClient(TodoList? snapshot = null) : IChatClient
{
    public const string Agent = "Checklist";

    public static AgentDefinition Profile(IAgentStore store, Func<Guid, bool> granted, RunTelemetryMiddleware? telemetry = null) =>
        new(Agent, "", new ChecklistClient(), [new TodoTool(store)],
            limits: new(maxModelCalls: 2, maxToolCalls: 1, maxQueuedInputs: 4, maxQueuedRuns: 4,
                maxInputChars: 4000, maxContextBytes: 65536, timeout: TimeSpan.FromSeconds(30)),
            allowTool: (context, call) => call.Name == TodoTool.ToolName && granted(context.ThreadId),
            middleware: new(model: [async (context, next, token) =>
            {
                var id = context.Run.ThreadId;
                if (!granted(id)) return;
                var state = await store.ReadAsync(id, token);
                if (state.Thread.Id == id && state.Thread.AgentId == Agent && granted(id))
                    next(new ChecklistClient(TodoTool.Read(state)));
            }])
            { Telemetry = telemetry });

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var last = messages.Last();
        var current = snapshot ?? throw new InvalidOperationException("Missing authorized checklist.");
        if (last.Role == ChatRole.Tool)
        {
            if (last.Contents is not [FunctionResultContent { Result: string result }] || !result.StartsWith('{'))
                return Say("Checklist request rejected.");
            var receipt = JsonSerializer.Deserialize<TodoResult>(result, TodoTool.Json);
            return Say(receipt?.Outcome switch
            {
                "applied" when current.Items.Length == 0 => "Checklist cleared.",
                "applied" when current.Items.FirstOrDefault(i => i.Status == "in_progress") is { } active =>
                    $"Working on {active.Title}. {current.Items.Count(i => i.Status == "completed")} of {current.Items.Length} completed.",
                "applied" => $"{current.Items.Count(i => i.Status == "completed")} of {current.Items.Length} completed.",
                "unchanged" => "Checklist already up to date.",
                "conflict" => "The checklist changed. Review it before trying again.",
                _ => "Invalid checklist. Use up to 20 single-line titles of 1–120 characters."
            });
        }

        var lines = last.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        TodoItem[] items;
        if (lines.Length > 1 && lines[0].Equals("plan", StringComparison.OrdinalIgnoreCase))
            items = lines.Skip(1).Select((title, i) => new TodoItem($"v{current.Version + 1}-{i + 1}", title, "pending")).ToArray();
        else if (last.Text.Equals("clear", StringComparison.OrdinalIgnoreCase))
            items = [];
        else if (last.Text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["start" or "done", var value] &&
            int.TryParse(value, out int index) && index > 0 && index <= current.Items.Length)
        {
            bool start = last.Text.TrimStart().StartsWith("start", StringComparison.OrdinalIgnoreCase);
            items = current.Items.Select((item, i) => i == index - 1 ? item with { Status = start ? "in_progress" : "completed" }
                : start && item.Status == "in_progress" ? item with { Status = "pending" } : item).ToArray();
        }
        else return Say("Send Plan followed by one item per line. Then use Start 1, Done 1 or Clear.");

        if (options?.Tools is not [AIFunctionDeclaration { Name: TodoTool.ToolName }])
            return Say("Checklist unavailable.");
        var args = JsonSerializer.SerializeToElement(new TodoWrite(current.Version, items), TodoTool.Json)
            .Deserialize<Dictionary<string, object?>>();
        var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), TodoTool.ToolName, args);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])) { FinishReason = ChatFinishReason.ToolCalls });

        static Task<ChatResponse> Say(string text) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}
