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

    internal static string Label(string input, bool returning) =>
        (returning ? "Return brief\n" : "Handoff brief\n") + input;

    internal static long Available(AgentDefinition agent, string? brief)
    {
        long remaining = agent.Limits.MaxContextBytes - Bytes(agent.SystemInstructions) - (brief == null ? 0 : Bytes(brief));
        foreach (var tool in agent.Declarations)
        {
            remaining -= Bytes(tool.Name) + Bytes(tool.Description) + Bytes(tool.JsonSchema.GetRawText());
        }
        return remaining;
    }

    public static List<ChatMessage>? Select(AgentDefinition agent, ThreadSnapshot snapshot,
        List<AgentMessage> current, HandoffHistory? frames, LinkedHistory? linked = null, string? hostInput = null)
    {
        var brief = frames?.PendingInput is { } input ? Label(input.Text, input.Target == null) : linked?.Mandatory;
        if (hostInput != null) brief = HostLabel(hostInput);
        var limit = agent.Middleware.ToolResultLimit;
        if (limit != null) current = current.ConvertAll(message => Inspect(message, limit.Project(message)));

        AgentMessage Inspect(AgentMessage source, AgentMessage projected)
        {
            if (source != projected && agent.Middleware.SensitiveData is { } guard &&
                source.Content.Any(block => block switch
                {
                    ToolResultBlock result => !guard.Allowed(result),
                    TextBlock text => !guard.Allowed(text.Text),
                    _ => false
                }))
                throw new SensitiveDataMiddleware.Blocked();
            return projected;
        }
        var remaining = Available(agent, brief) - current.Sum(Size);
        if (remaining < 0)
            return null;

        var history = snapshot.Messages;
        var summary = frames == null && linked == null && hostInput == null && snapshot.LinkedRootId == null
            ? agent.Middleware.ConversationSummary : null;
        var old = agent.Middleware.ClearOldToolResults?.Select(snapshot, frames);
        // Only previously dispatched inner calls are known to have used the proxy.
        // A rejected direct proposal must never look like a successful unwrap.
        var dispatched = agent.Discovery == null ? null : snapshot.Invocations
            .Where(i => i.Status == InvocationStatus.Succeeded && agent.Discovery.Mapped(i.Call.Name))
            .Select(i => (i.RunId, i.Call.CallId)).ToHashSet();
        var end = history.Length;
        var selected = new Stack<ChatMessage>();
        for (var index = snapshot.Runs.Length - 1; index >= 0; index--)
        {
            var run = snapshot.Runs[index];
            var start = end;
            while (start > 0 && history[start - 1].RunId == run.Id)
                start--;

            if (frames != null && !frames.Active.Runs.Contains(run.Id))
            {
                end = start;
                continue;
            }

            // A failed guard can leave a whole initial batch or a trailing
            // steering batch in the audit log after earlier dispatched calls.
            if (run.Status != RunStatus.Completed)
            {
                if (run.ModelCalls == 0 && run.ToolCalls == 0)
                    end = start;
                while (end > start && history[end - 1].Role == MessageRole.User)
                    end--;
            }
            string? prior = null;
            if (end > start && hostInput != null)
            {
                prior = HostLabel(run.Input);
                remaining -= Bytes(prior);
            }
            if (end > start && run.ContinuationOf is Guid source)
            {
                prior = Label(run.Input, frames!.Inputs[source].Target == null);
                remaining -= Bytes(prior);
            }
            if (end > start && run.ModelCalls > 0 && linked != null &&
                linked.Prior.TryGetValue(run.Id, out var data))
            {
                prior = data;
                remaining -= Bytes(prior);
            }
            var summarize = summary != null && index < snapshot.Runs.Length - summary.KeepTurns &&
                run is { Status: RunStatus.Completed, ToolCalls: 0, ContinuationOf: null, DeliveryId: null } &&
                end - start == 2 && history[start] is { Role: MessageRole.User, Content: [TextBlock] } &&
                history[start + 1].Role == MessageRole.Assistant &&
                !snapshot.Invocations.Any(i => i.RunId == run.Id);
            var turn = new AgentMessage[end - start];
            for (var i = start; i < end; i++)
            {
                var projected = Previous(history[i]);
                if (summarize && i == start + 1) projected = summary!.Project(projected);
                turn[i - start] = projected;
                remaining -= Size(projected);
            }
            if (remaining < 0)
                break;
            for (int i = turn.Length - 1; i >= 0; i--)
                selected.Push(Project(Inspect(history[start + i], turn[i]), true));
            end = start;
            if (prior != null)
                selected.Push(new(ChatRole.User, prior));
        }

        if (frames?.Active is { IncludeShared: true, Entry: { } entry })
        {
            foreach (var ordinal in entry.SharedUserOrdinals.Reverse())
            {
                var user = history[checked((int)ordinal)];
                var reply = history[checked((int)ordinal + 1)];
                remaining -= Size(user) + Size(reply);
                if (remaining < 0)
                    break;
                selected.Push(Project(reply));
                selected.Push(Project(user));
            }
        }

        if (linked != null)
        {
            for (int i = linked.Shared.Length - 2; i >= 0; i -= 2)
            {
                remaining -= Size(linked.Shared[i]) + Size(linked.Shared[i + 1]);
                if (remaining < 0)
                    break;
                selected.Push(Project(linked.Shared[i + 1]));
                selected.Push(Project(linked.Shared[i]));
            }
        }

        List<ChatMessage> messages = [];
        messages.Add(new(ChatRole.System, agent.SystemInstructions));
        messages.AddRange(selected);
        if (brief != null)
            messages.Add(new(ChatRole.User, brief));
        messages.AddRange(current.Select(message => Project(message)));
        return messages;

        // Unprivileged model context only. Never append a fictitious user
        // message to the journal or promote host input to system instructions.
        static string HostLabel(string input) => "Host instruction\n" + input;

        AgentMessage Previous(AgentMessage message)
        {
            if (old is { Count: > 0 }) message = ClearOldToolResultsMiddleware.Project(message, old);
            if (limit != null) message = limit.Project(message);
            if (dispatched == null || !message.Content.OfType<ToolCallBlock>().Any(IsInner))
                return message;
            return new(message.ThreadId, message.RunId, message.Ordinal, message.CreatedUtc, message.Role,
                message.Content.Select(b => b is ToolCallBlock c && IsInner(c) ? DeferredCalls.Wrap(c) : b));

            bool IsInner(ToolCallBlock call) => dispatched.Contains((message.RunId, call.CallId));
        }

        ChatMessage Project(AgentMessage message, bool historical = false)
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
                    ToolResultBlock result when historical && agent.Discovery != null && (SkillDiscovery.IsDiscovery(result.Name) || result.IsError) =>
                        new FunctionResultContent(result.CallId, "{}"),
                    ToolResultBlock result => new FunctionResultContent(result.CallId, result.Text),
                    _ => throw new InvalidDataException()
                });
            return new(role, contents);
        }
    }
}
