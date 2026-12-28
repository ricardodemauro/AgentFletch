using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.Todo;
using Microsoft.Extensions.AI;

// The grant is for a single synthetic record, never an OS or account directory.
internal sealed class DirectoryProfile : ITool<DirectoryProfile.Entry, string>
{
    public const string Agent = "Directory", Route = "v1/ollama/gpt-oss:120b", Binding = Agent + "/" + Route;
    public const string Lookup = "directory_lookup", Answer = "HARBOR-47";
    public sealed record Entry([property: Range(7, 7)] int Id);
    public string Name => Lookup;
    public string Description => "Return the reference code for synthetic directory entry 7. Supply integer id 7.";
    public ValueTask<string> ExecuteAsync(Entry input, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Id != 7) throw new InvalidDataException();
        return ValueTask.FromResult(Answer);
    }

    public static bool Valid(JsonElement args) => args.ValueKind == JsonValueKind.Object &&
        args.EnumerateObject().Count() == 1 && args.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number) && number == 7;

    public static bool Known(ThreadSnapshot state)
    {
        var calls = state.Messages.SelectMany(m => m.Content.OfType<ToolCallBlock>().Select(c => (m.RunId, Call: c))).ToArray();
        var results = state.Messages.SelectMany(m => m.Content.OfType<ToolResultBlock>().Select(r => (m.RunId, Result: r))).ToArray();
        return calls.Length == state.Invocations.Length &&
            results.Length == state.Invocations.Count(i => i.Result != null) &&
            state.Invocations.All(i => i.Call.Name == Lookup && Valid(i.Call.Arguments) &&
                calls.Count(c => c.RunId == i.RunId && c.Call.Name == Lookup && c.Call.CallId == i.Call.CallId && Valid(c.Call.Arguments)) == 1 &&
                (i.Result == null ? i.Status is InvocationStatus.Pending or InvocationStatus.Executing :
                    i.Result.Name == Lookup && i.Result.CallId == i.Call.CallId &&
                    (i.Status == InvocationStatus.Succeeded ? !i.Result.IsError && i.Result.Text == JsonSerializer.Serialize(Answer) : i.Result.IsError) &&
                    results.Count(r => r.RunId == i.RunId && r.Result.Name == Lookup && r.Result.CallId == i.Call.CallId &&
                        r.Result.IsError == i.Result.IsError && r.Result.Text == i.Result.Text) == 1));
    }
}

// Map the actual native declaration and paired journal entries to OpenAI chat.
// Only AgentRunner may dispatch, checkpoint or request a continuation.
internal sealed class ToolTurn(ThreadSnapshot? checklist)
{
    private readonly string name = checklist == null ? DirectoryProfile.Lookup : TodoTool.ToolName;
    private string? call;
    private string arguments = "";
    public bool Proposed => call != null;

    public void Configure(Dictionary<string, object> payload, IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        if (options?.Tools is not [AIFunctionDeclaration tool] || tool.Name != name)
            throw new InvalidDataException();
        payload["stream_options"] = new { include_usage = true };
        payload["tools"] = new[] { new { type = "function", function = new { name = tool.Name, description = tool.Description, parameters = tool.JsonSchema } } };
        List<object> history = [];
        string? pending = null;
        JsonElement args = default;
        var current = checklist == null ? null : TodoTool.Read(checklist);
        foreach (var message in messages)
        {
            var role = message.Role.Value;
            if (pending != null)
            {
                if (role != "tool" || message.Contents is not [FunctionResultContent result] || result.CallId != pending ||
                    result.Result is not string content)
                    throw new InvalidDataException();
                if (checklist != null)
                    content = ChecklistContent(checklist, pending, args, content);
                else if (content != JsonSerializer.Serialize(DirectoryProfile.Answer))
                    throw new InvalidDataException();
                history.Add(new { role, tool_call_id = pending, content });
                pending = null;
            }
            else if (role == "assistant" && message.Contents is [FunctionCallContent proposal] &&
                proposal.Name == name)
            {
                pending = proposal.CallId;
                args = JsonSerializer.SerializeToElement(proposal.Arguments);
                if (checklist == null && !DirectoryProfile.Valid(args)) throw new InvalidDataException();
                var function = new { name = proposal.Name, arguments = JsonSerializer.Serialize(proposal.Arguments) };
                history.Add(new { role, tool_calls = new[] { new { id = pending, type = "function", function } } });
            }
            else if (role is "user" or "assistant" or "system" && message.Contents.All(c => c is TextContent))
            {
                history.Add(new { role, content = message.Text });
                // Item titles are untrusted data. Keep the system instructions fixed.
                if (role == "system" && current != null)
                    history.Add(new { role = "user", content = "Current checklist data: " + JsonSerializer.Serialize(current, TodoTool.Json) });
            }
            else throw new InvalidDataException();
        }
        if (pending != null) throw new InvalidDataException();
        payload["messages"] = history;
    }

    // Recovered calls can remain in the model window. Never replay a write or
    // send internal error text. An active continuation needs a confirmed receipt.
    internal static string ChecklistContent(ThreadSnapshot state, string id, JsonElement args, string content)
    {
        foreach (var i in state.Invocations)
        {
            if (i.Call.Name != TodoTool.ToolName || i.Call.CallId != id || !JsonElement.DeepEquals(i.Call.Arguments, args) ||
                i.Result is not { Name: TodoTool.ToolName } result || result.CallId != id || result.Text != content)
                continue;
            if (i.Status == InvocationStatus.Succeeded && !result.IsError) return content;
            if (i.RunId != state.Thread.ActiveRunId && result.IsError &&
                i.Status is InvocationStatus.Rejected or InvocationStatus.Uncertain)
                return "Earlier checklist change was not confirmed. Do not retry.";
        }
        throw new InvalidDataException();
    }

    public void Append(JsonElement calls, string key)
    {
        var item = calls.EnumerateArray().Single();
        var function = item.GetProperty("function");
        if (item.GetProperty("index").GetInt32() != 0 ||
            item.EnumerateObject().Any(p => p.Name is not ("index" or "id" or "type" or "function")) ||
            function.EnumerateObject().Any(p => p.Name is not ("name" or "arguments")) ||
            item.TryGetProperty("type", out var type) && !type.ValueEquals("function"))
            throw new InvalidDataException();
        if (call == null)
        {
            call = item.GetProperty("id").GetString();
            if (call is not { Length: > 0 and <= 128 } || call.Contains(key, StringComparison.Ordinal) ||
                call.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                !item.GetProperty("type").ValueEquals("function") ||
                !function.GetProperty("name").ValueEquals(name))
                throw new InvalidDataException();
        }
        else if (item.TryGetProperty("id", out _) || function.TryGetProperty("name", out _))
            throw new InvalidDataException();
        if (function.TryGetProperty("arguments", out var part))
            arguments += part.GetString() ?? throw new InvalidDataException();
        if (arguments.Length > (checklist == null ? 256 : 16384)) throw new InvalidDataException();
    }

    public FunctionCallContent Complete(string key)
    {
        using var doc = JsonDocument.Parse(arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (checklist == null)
        {
            if (!DirectoryProfile.Valid(doc.RootElement)) throw new InvalidDataException();
        }
        else
        {
            var input = doc.RootElement.Deserialize<TodoWrite>(TodoTool.Json) ?? throw new InvalidDataException();
            if (input.ExpectedVersion < 0 || !TodoTool.Valid(input.Items) ||
                input.Items.Any(i => i.Title.Contains(key, StringComparison.Ordinal) || i.Id.Contains(key, StringComparison.Ordinal)))
                throw new InvalidDataException();
        }
        return new(call!, name, doc.RootElement.Deserialize<Dictionary<string, object?>>());
    }
}
