using System.Text.Json;
using Microsoft.Extensions.AI;

// The fixture handles only host-formatted assignments and notes. The child
// receives the attendance count but needs the parent's private reserve policy.
internal sealed class PlannerClient(bool child, bool detached = false) : LocalControlClient
{
    public const string Note = "Planner note: ", Follow = "Queued note: ";
    public static string Assignment(int count, bool available, bool detached) =>
        $"Workshop for {count} people. " + (detached ? "Check supplies in the background." : available ? "Stay available." : "Wait for Supplies.");
    public static string Report(int count) => $"Prepare {count + 2} packs for {count} attendees, including 2 spares.";
    public static string Ack(string note, bool detached) =>
        detached && note.Equals("When does check-in open?", StringComparison.OrdinalIgnoreCase)
            ? "Check-in opens at 9 am."
            : $"Saved a note for {(detached ? Plans.Organizer : Plans.Parent)} ({note.Length} characters).";

    private static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text))
    { FinishReason = ChatFinishReason.Stop };

    private static ChatResponse Call(string name, Dictionary<string, object?> args) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
        { FinishReason = ChatFinishReason.ToolCalls };

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var text = messages.Last().Text;
        if (!child)
        {
            foreach (var prefix in new[] { Note, Follow })
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                {
                    await Task.Delay(3000, cancellationToken);
                    return Reply(Ack(text[prefix.Length..], detached));
                }
            if (text.StartsWith("Workshop for ", StringComparison.Ordinal))
            {
                var count = int.Parse(text.Split(' ')[2]);
                await Task.Delay(750, cancellationToken);
                var args = new Dictionary<string, object?>
                {
                    ["targetId"] = Plans.Child,
                    ["brief"] = new
                    {
                        objective = "Calculate workshop pack quantity.",
                        relevantContext = count.ToString(),
                        priorDecisions = "One per attendee.",
                        constraints = "Ask the parent how many spare packs to add.",
                        expectedResult = "Pack count including spares."
                    }
                };
                if (!detached)
                    args["continue_parent"] = text.EndsWith("Stay available.", StringComparison.Ordinal);
                return Call(detached ? "detach_task" : "delegate_task", args);
            }
        }

        var lines = text.Split('\n');
        if (child && lines.Length == 2)
        {
            await Task.Delay(5500, cancellationToken);
            return Call("ask_parent", new() { ["text"] = "How many spare packs?" });
        }
        using var data = JsonDocument.Parse(lines[^1]);
        var item = data.RootElement;
        var kind = item.GetProperty("kind").GetString();
        await Task.Delay(kind == "ContinueParent" ? 450 : 1250, cancellationToken);
        switch (kind)
        {
            case "Question" when !child && item.GetProperty("text").GetString() == "How many spare packs?":
                return Call("answer_child", new()
                {
                    ["taskId"] = item.GetProperty("taskId").GetGuid(),
                    ["questionId"] = item.GetProperty("questionId").GetGuid(),
                    ["text"] = "2"
                });
            case "Answer" when child:
                using (var brief = JsonDocument.Parse(lines[1]))
                {
                    var count = int.Parse(brief.RootElement.GetProperty("relevantContext").GetString()!);
                    var reserve = int.Parse(item.GetProperty("text").GetString()!);
                    return Reply((count + reserve).ToString());
                }
            case "ContinueParent" when !child:
                return Reply("I can save workshop notes while Supplies works.");
            case "Result" when !child:
                var outcome = item.GetProperty("outcome");
                return Reply(outcome.GetProperty("status").GetString() == "Completed"
                    ? Report(int.Parse(outcome.GetProperty("text").GetString()!) - 2) : "Supply check ended without a count.");
            default:
                throw new InvalidDataException();
        }
    }
}
