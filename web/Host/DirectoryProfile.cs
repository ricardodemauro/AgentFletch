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
internal sealed class ToolTurn(ThreadSnapshot? checklist, bool inspecting, ReviewStage? stage = null)
{
    private string? name;
    internal bool Planning => checklist?.Thread.AgentId == CloudPlanner.Label;
    private bool Allowed(string? tool) => Planning ? tool is "list_skills" or "load_skill" or "call_tool" : stage != null ? stage.Wire(tool) : checklist == null ? tool == DirectoryProfile.Lookup :
        tool == TodoTool.ToolName || inspecting && WorkspaceProfile.Reader(tool);
    private bool Offered(string? tool) => stage is { Hybrid: true } ? stage.Wire(tool) : stage != null ? stage.Offers(tool) : Allowed(tool) && (!inspecting || tool != TodoTool.ToolName ||
        checklist?.Thread.ActiveRunId is Guid run && WorkspaceProfile.CanPlan(checklist, run));
    private string? call;
    private string arguments = "";
    public bool HasOffers { get; private set; }
    public bool Proposed => call != null;

    public void Configure(Dictionary<string, object> payload, IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var tools = options?.Tools?.Cast<AIFunctionDeclaration>().ToArray();
        if (tools == null || (stage == null && tools.Length != (Planning ? 3 : inspecting ? 4 : 1)) || tools.Any(t => !Allowed(t.Name)) ||
            tools.DistinctBy(t => t.Name).Count() != tools.Length)
            throw new InvalidDataException();
        payload["stream_options"] = new { include_usage = true };
        var offered = tools.Where(t => Offered(t.Name) && (stage is not { Hybrid: true } ||
            t.Name != TodoTool.ToolName || stage.Plan)).ToArray();
        HasOffers = offered.Length != 0;
        if (HasOffers) payload["tools"] = offered.Select(tool => new
        {
            type = "function",
            function = new { name = tool.Name, description = tool.Description, parameters = tool.JsonSchema }
        });
        List<object> history = [];
        string? pending = null;
        string? pendingName = null;
        JsonElement args = default;
        var current = Planning || checklist == null || stage?.Child == true ? null : TodoTool.Read(checklist);
        // Plain chat history selects a contiguous suffix of runs. Tool call IDs
        // are unique only within a run, so match receipts by position too.
        var window = messages.ToArray();
        if (Planning) window = CloudPlanner.Window(checklist!, window);
        int remaining = window.Count(m => m.Role == ChatRole.Tool);
        foreach (var message in window)
        {
            var role = message.Role.Value;
            if (pending != null)
            {
                if (role != "tool" || message.Contents is not [FunctionResultContent result] || result.CallId != pending ||
                    result.Result is not string content)
                    throw new InvalidDataException();
                if (checklist != null)
                {
                    if (Planning || stage is { Hybrid: true })
                    {
                        if (remaining < 1 || remaining > checklist.Invocations.Length) throw new InvalidDataException();
                        var receipt = checklist.Invocations[^remaining];
                        if (pendingName == "call_tool" && receipt.Call.Name != pendingName)
                        {
                            if (args.EnumerateObject().Count() != 2 || !args.GetProperty("name").ValueEquals(receipt.Call.Name) ||
                                (Planning ? receipt.Call.Name is not ("list_agents" or "get_schedule" or "list_schedules") : receipt.Call.Name != "list_agents" && !stage!.Known(receipt.Call.Name)) ||
                                WorkspaceProfile.Reader(receipt.Call.Name) || receipt.Call.Name == TodoTool.ToolName)
                                throw new InvalidDataException();
                            pendingName = receipt.Call.Name;
                            args = args.GetProperty("arguments");
                        }
                        if (receipt.RunId != checklist.Thread.ActiveRunId && (receipt.Result?.IsError == true ||
                            pendingName is "list_skills" or "load_skill"))
                        {
                            if (content != "{}" || receipt.Result == null) throw new InvalidDataException();
                            content = receipt.Result.Text;
                        }
                    }
                    content = ChecklistContent(checklist, pending, args, content, pendingName!, remaining--, stage?.Hybrid == true);
                }
                else if (content != JsonSerializer.Serialize(DirectoryProfile.Answer))
                    throw new InvalidDataException();
                history.Add(new { role, tool_call_id = pending, content });
                pending = null;
            }
            else if (role == "assistant" && message.Contents is [FunctionCallContent proposal] &&
                Allowed(proposal.Name))
            {
                pending = proposal.CallId;
                pendingName = proposal.Name;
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
    internal static string ChecklistContent(ThreadSnapshot state, string id, JsonElement args, string content, string tool = TodoTool.ToolName, int remaining = 1, bool hybrid = false)
    {
        if (remaining < 1 || remaining > state.Invocations.Length) throw new InvalidDataException();
        var i = state.Invocations[^remaining];
        if (i.Call.Name != tool || i.Call.CallId != id || !JsonElement.DeepEquals(i.Call.Arguments, args) ||
            i.Result is not { } result || result.Name != tool || result.CallId != id || result.Text != content)
            throw new InvalidDataException();
        if (i.Status == InvocationStatus.Succeeded && !result.IsError)
            return tool != TodoTool.ToolName && i.RunId != state.Thread.ActiveRunId
                ? "Prior file result omitted. Read again if needed." : content;
        // Only the runner's paired, pre-dispatch corrections may continue.
        if (hybrid && i.RunId == state.Thread.ActiveRunId && i.Status == InvocationStatus.Rejected &&
            result.IsError && content.Length <= 16384 && content.StartsWith('{'))
        {
            var error = JsonElement.Parse(content);
            if (error.GetProperty("executed").ValueKind == JsonValueKind.False &&
                error.GetProperty("code").GetString() is "invalid_arguments" or "skill_not_loaded")
                return content;
        }
        if (i.RunId != state.Thread.ActiveRunId && result.IsError &&
            i.Status is InvocationStatus.Rejected or InvocationStatus.Uncertain)
            return tool != TodoTool.ToolName ? "Earlier read was not confirmed." : "Earlier checklist change was not confirmed. Do not retry.";
        throw new InvalidDataException();
    }

    public void Append(JsonElement item, string key, Func<CompletionStop, InvalidDataException> reject)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var index) ||
            index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var position) ||
            !item.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            throw reject(CompletionStop.MalformedCall);
        if (position != 0) throw reject(CompletionStop.WrongIndex);
        if (item.EnumerateObject().Any(p => p.Name is not ("index" or "id" or "type" or "function")) ||
            function.EnumerateObject().Any(p => p.Name is not ("name" or "arguments")) ||
            item.TryGetProperty("type", out var type) && !type.ValueEquals("function"))
            throw new InvalidDataException();
        if (call == null)
        {
            name = function.GetProperty("name").GetString();
            call = item.GetProperty("id").GetString();
            if (call is not { Length: > 0 and <= 128 } || call.Contains(key, StringComparison.Ordinal) ||
                call.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                !item.GetProperty("type").ValueEquals("function") ||
                !Offered(name) || stage is { Hybrid: true } && name == TodoTool.ToolName && !stage.Offers(name))
                throw new InvalidDataException();
        }
        else if (item.TryGetProperty("id", out _) || function.TryGetProperty("name", out _))
            throw reject(CompletionStop.DuplicateIdentity);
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
        else if (name == TodoTool.ToolName)
        {
            var input = doc.RootElement.Deserialize<TodoWrite>(TodoTool.Json) ?? throw new InvalidDataException();
            if (input.ExpectedVersion < 0 || !TodoTool.Valid(input.Items) ||
                input.Items.Any(i => i.Title.Contains(key, StringComparison.Ordinal) || i.Id.Contains(key, StringComparison.Ordinal)))
                throw new InvalidDataException();
        }
        if (inspecting && Reflects(doc.RootElement, key))
            throw new InvalidDataException();
        return new(call!, name!, doc.RootElement.Deserialize<Dictionary<string, object?>>());
    }

    private static bool Reflects(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name.Contains(key, StringComparison.Ordinal) || Reflects(p.Value, key)),
        JsonValueKind.Array => value.EnumerateArray().Any(v => Reflects(v, key)),
        JsonValueKind.String => value.GetString()!.Contains(key, StringComparison.Ordinal),
        _ => false
    };
}
