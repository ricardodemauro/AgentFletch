using System.Text.Json;
using Microsoft.Extensions.AI;

// Offline fixture. Both control calls go through the runner's registered schemas.
internal sealed class ReviewClient(bool reviewer) : LocalControlClient
{
    internal static string Report(string input)
    {
        var tasks = input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var missing = tasks.Select((line, i) => (line, i))
            .Where(t => !t.line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(word => word.StartsWith('@') && word.Length > 1))
            .Select(t => t.i + 1).ToArray();
        if (tasks.Length == 1 && missing.Length == 0)
            return "The task has an owner.";
        return missing.Length == 0 ? $"All {tasks.Length} tasks have an owner."
            : $"{tasks.Length - missing.Length} of {tasks.Length} tasks have an owner. Add an @owner to " +
                (missing.Length == 1 ? "line " : "lines ") + string.Join(", ", missing) + ".";
    }

    private static string Context(string message, string label)
    {
        if (!message.StartsWith(label, StringComparison.Ordinal))
            throw new InvalidDataException();
        using var brief = JsonDocument.Parse(message[label.Length..]);
        return brief.RootElement.GetProperty("relevantContext").GetString()!;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var text = messages.Last().Text;
        var tool = options?.Tools?.SingleOrDefault()?.Name;
        // Make the three ownership phases observable with the local fixture.
        await Task.Delay(tool == null ? 450 : reviewer ? 1500 : 3000, cancellationToken);
        if (!reviewer && tool == null)
            return new(new ChatMessage(ChatRole.Assistant, Context(text, "Return brief\n")))
            { FinishReason = ChatFinishReason.Stop };

        if (tool != (reviewer ? "return_to_agent" : "transfer_to_agent"))
            throw new InvalidDataException();
        var args = new Dictionary<string, object?>
        {
            ["brief"] = new
            {
                objective = reviewer ? "Deliver the checked counts." : "Check owner tags on each task.",
                relevantContext = reviewer ? Report(Context(text, "Handoff brief\n")) : text,
                priorDecisions = "One task per nonempty line.",
                constraints = "Private review. Do not delegate further.",
                expectedResult = "Ownership count and missing line numbers."
            }
        };
        if (!reviewer)
            args["targetId"] = Reviews.Reviewer;
        return new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args)]))
        { FinishReason = ChatFinishReason.ToolCalls };
    }

}

internal abstract class LocalControlClient : IChatClient
{
    public abstract Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
