using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

internal static class ModelHistory
{
    // Count UTF-8 payload bytes, independent of provider framing or tokenization.
    private static long Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    private static long Size(AgentMessage message) => message.Content.Sum(block => block switch
    {
        TextBlock text => Bytes(text.Text),
        ToolCallBlock call => Bytes(call.CallId) + Bytes(call.Name) + Bytes(call.Arguments.GetRawText()),
        ToolResultBlock result => Bytes(result.CallId) + Bytes(result.Text),
        _ => throw new InvalidDataException()
    });

    public static List<ChatMessage>? Select(AgentDefinition agent, ThreadSnapshot snapshot,
        List<AgentMessage> current)
    {
        long remaining = agent.Limits.MaxContextBytes - Bytes(agent.Instructions) - current.Sum(Size);
        foreach (var descriptor in agent.ToolRegistry.Values)
        {
            var tool = descriptor.Declaration;
            remaining -= Bytes(tool.Name) + Bytes(tool.Description) + Bytes(tool.JsonSchema.GetRawText());
        }
        if (remaining < 0)
            return null;

        var history = snapshot.Messages;
        var end = history.Length;
        var selected = new Stack<AgentMessage>();
        for (var index = snapshot.Runs.Length - 1; index >= 0; index--)
        {
            var run = snapshot.Runs[index];
            var start = end;
            while (start > 0 && history[start - 1].RunId == run.Id)
                start--;

            // A failed guard can leave a whole initial batch or a trailing
            // steering batch in the audit log after earlier dispatched calls.
            if (run.Status != RunStatus.Completed)
            {
                if (run.ModelCalls == 0 && run.ToolCalls == 0)
                    end = start;
                while (end > start && history[end - 1].Role == MessageRole.User)
                    end--;
            }
            for (var i = start; i < end; i++)
                remaining -= Size(history[i]);
            if (remaining < 0)
                break;
            while (end > start)
                selected.Push(history[--end]);
        }

        List<ChatMessage> messages = [];
        if (agent.Instructions.Length != 0)
            messages.Add(new(ChatRole.System, agent.Instructions));
        messages.AddRange(selected.Select(Project));
        messages.AddRange(current.Select(Project));
        return messages;

        static ChatMessage Project(AgentMessage message)
        {
            var role = message.Role switch
            {
                MessageRole.User => ChatRole.User,
                MessageRole.Tool => ChatRole.Tool,
                _ => ChatRole.Assistant
            };
            List<AIContent> contents = [];
            foreach (var block in message.Content)
                contents.Add(block switch
                {
                    TextBlock text => new TextContent(text.Text),
                    ToolCallBlock call => new FunctionCallContent(call.CallId, call.Name,
                        call.Arguments.Deserialize<Dictionary<string, object?>>()),
                    ToolResultBlock result => new FunctionResultContent(result.CallId, result.Text),
                    _ => throw new InvalidDataException()
                });
            return new(role, contents);
        }
    }
}
