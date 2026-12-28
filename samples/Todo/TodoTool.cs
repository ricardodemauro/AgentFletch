using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;

namespace AgentFletch.Tools.Todo;

public sealed record TodoItem([property: StringLength(32, MinimumLength = 1)] string Id,
    [property: StringLength(120, MinimumLength = 1)] string Title, string Status);
public sealed record TodoWrite(int ExpectedVersion, TodoItem[] Items);
public sealed record TodoList(int Version, TodoItem[] Items);
public sealed record TodoResult(string Schema, string Outcome, TodoList Current);

/// <summary>Reserve write_todo for this contract across the entire thread.
/// Grant only to agents allowed to read the shared checklist and replace it.</summary>
public sealed class TodoTool(IAgentStore store) : ITool<TodoWrite, TodoResult>
{
    public const string ToolName = "write_todo";
    private const string Schema = "todo.v1";
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public string Name => ToolName;
    public string Description => "Replace this thread's ordered checklist. Supply expectedVersion (initially 0) and all items, [] to clear. " +
        "Up to 20 unique stable ids (ASCII letters, digits, _ or -), trimmed single-line titles and statuses pending, in_progress or completed. " +
        "Only one in_progress. On conflict inspect current before revising.";

    internal static bool Valid(TodoItem[] items)
    {
        if (items.Length > 20) return false;
        HashSet<string> seen = new(StringComparer.Ordinal);
        int active = 0;
        foreach (var item in items)
        {
            if (item == null || item.Id is not { Length: > 0 and <= 32 } ||
                item.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) || !seen.Add(item.Id) ||
                item.Title is not { Length: > 0 and <= 120 } || item.Title.Trim() != item.Title ||
                item.Title.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') ||
                item.Status is not ("pending" or "in_progress" or "completed") ||
                item.Status == "in_progress" && ++active > 1)
                return false;
        }
        return true;
    }

    internal static TodoResult Decide(TodoList current, TodoWrite request)
    {
        if (request.ExpectedVersion < 0 || !Valid(request.Items)) return new(Schema, "invalid", current);
        if (request.ExpectedVersion != current.Version) return new(Schema, "conflict", current);
        if (request.Items.SequenceEqual(current.Items)) return new(Schema, "unchanged", current);
        return new(Schema, "applied", new(checked(current.Version + 1), [.. request.Items]));
    }

    // No separate mutation. AgentRunner commits the typed result together with
    // its transcript and invocation. Later cancellation cannot undo that commit.
    public async ValueTask<TodoResult> ExecuteAsync(TodoWrite input, ToolContext context, CancellationToken cancellationToken)
    {
        var state = await store.ReadAsync(context.ThreadId, cancellationToken);
        if (state.Thread.Id != context.ThreadId || state.Thread.ActiveRunId != context.RunId ||
            !state.Invocations.Any(i => i.RunId == context.RunId && i.Status == InvocationStatus.Executing &&
                i.Call.CallId == context.CallId && i.Call.Name == ToolName &&
                JsonElement.DeepEquals(i.Call.Arguments, JsonSerializer.SerializeToElement(input, Json))))
            throw new InvalidOperationException("Checklist requires the executing thread lease.");
        cancellationToken.ThrowIfCancellationRequested();
        return Decide(Read(state), input);
    }

    public static TodoList Read(ThreadSnapshot state)
    {
        TodoList current = new(0, []);
        foreach (var invocation in state.Invocations)
        {
            var call = invocation.Call;
            if (call.Name != ToolName || invocation.Status != InvocationStatus.Succeeded) continue;
            if (invocation.Result is not { IsError: false, Name: ToolName, Details: { } details } result ||
                result.CallId != call.CallId || details.GetRawText() != result.Text ||
                call.Arguments.Deserialize<TodoWrite>(Json) is not { } request)
                throw new InvalidDataException("Invalid checklist receipt.");
            var expected = Decide(current, request);
            if (!JsonElement.DeepEquals(details, JsonSerializer.SerializeToElement(expected, Json)))
                throw new InvalidDataException("Inconsistent checklist result.");
            current = expected.Current;
        }
        return current;
    }
}
