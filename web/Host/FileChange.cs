using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentFletch;
using Microsoft.Extensions.AI;

// Parse historical requests independently of the current operator grant. Never parse a
// target, operation or approval from a model response or previous message.
internal sealed record NoteRequest(string Operation, string Path, string Brief)
{
    internal static NoteRequest? From(ThreadSnapshot state)
    {
        if (state.Runs.FirstOrDefault() is not { ContinuationOf: null, DeliveryId: null } run) return null;
        if (run.Input == "List") return new("List", "", "");
        var parts = run.Input.Split(' ', 3);
        if (parts.Length < 2 || !EditorGrant.Canonical(parts[1])) return null;
        if (parts is ["Read", _]) return new("Read", parts[1], "");
        return parts is ["Create" or "Edit", _, var brief] && Safe(brief) ? new(parts[0], parts[1], brief) : null;
    }

    // Defense in depth only. An operator must never grant a tree with secrets.
    private static readonly Regex Sensitive = new(
        @"password|api[ _-]?key|private key|access[ _-]?token|bearer |secret|[a-z0-9_+/=-]{40}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static bool Safe(string text) => text.Length is > 0 and <= 2048 && !string.IsNullOrWhiteSpace(text)
        && text.All(c => c is '\n' or >= ' ' and <= '~') && text.Count(c => c == '\n') < 200 && !Sensitive.IsMatch(text);
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal NoteCall Read => Operation == "List"
        ? new("source", "glob", new() { ["root"] = "notes", ["pattern"] = "*.txt" })
        : new("source", "read_file", new() { ["root"] = "notes", ["path"] = Path, ["limit"] = 200 });

    internal string? Original(ThreadSnapshot state)
    {
        if (state.Invocations.FirstOrDefault() is not
            {
                Status: InvocationStatus.Succeeded,
                Result: { CallId: "source", Name: var name, IsError: false, Details: { } page }
            } item ||
            name != Read.Tool || item.RunId != state.Runs[0].Id || !Read.Matches(item.Call)) return null;
        if (Operation == "List")
        {
            var files = page.GetProperty("files");
            if (files.ValueKind != JsonValueKind.Array) return null;
            return files.GetArrayLength() == 0 ? "No visible notes." :
                string.Join(", ", files.EnumerateArray().Select(f => f.GetString()));
        }
        if (page.GetProperty("text").GetString() is not string text) return null;
        return Safe(text) && page.GetProperty("revision").ValueEquals(Hash(text)) ? text : null;
    }
}

internal sealed record NoteCall(string Id, string Tool, Dictionary<string, object?> Arguments)
{
    internal bool Matches(ToolCallBlock call) => call.CallId == Id && call.Name == Tool &&
        JsonElement.DeepEquals(call.Arguments, JsonSerializer.SerializeToElement(Arguments));
    internal ChatResponseUpdate Turn => new(ChatRole.Assistant, [new FunctionCallContent(Id, Tool, Arguments)])
    { FinishReason = ChatFinishReason.ToolCalls };
}

internal sealed record FileChange(Guid Thread, Guid Run, string Agent, NoteRequest Request, string? Before, string After)
{
    internal const string Prefix = "Proposed text only. Review change before saving.\n\n";
    internal static FileChange? From(ThreadSnapshot state)
    {
        if (NoteRequest.From(state) is not { Operation: "Create" or "Edit" } request ||
            state.Runs[0] is not { Status: RunStatus.Completed } first ||
            state.Messages.LastOrDefault(m => m.RunId == first.Id && m.Role == MessageRole.Assistant)?.Content
                is not [TextBlock block] || !block.Text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var before = request.Operation == "Edit" ? request.Original(state) : null;
        var after = block.Text[Prefix.Length..];
        if (request.Operation == "Edit" && before == null || before == after || !NoteRequest.Safe(after)) return null;
        return new(state.Thread.Id, first.Id, state.Thread.AgentId, request, before, after);
    }

    internal string Digest => NoteRequest.Hash(JsonSerializer.Serialize(new { Thread, Run, Agent, Request, Before, After }));
    internal OwnerDecision Claim => new("notes-v1", Run, Digest);
    internal string Command => $"Approve {Request.Operation} {Request.Path} {Digest}";
    internal NoteCall Write => Before == null
        ? new("save", "write_file", new() { ["root"] = "notes", ["path"] = Request.Path, ["mode"] = "create", ["content"] = After })
        : new("save", "edit_file", new()
        {
            ["root"] = "notes",
            ["path"] = Request.Path,
            ["oldText"] = Before,
            ["newText"] = After,
            ["expectedRevision"] = NoteRequest.Hash(Before)
        });

    internal string Outcome(ThreadSnapshot state)
    {
        if (state.Runs.ElementAtOrDefault(1) is not { ContinuationOf: null, DeliveryId: null } second ||
            second.Input != Command || state.Invocations.LastOrDefault() is not
            {
                Status: InvocationStatus.Succeeded,
                Result: { CallId: "save", IsError: false, Details: { } result }
            } item ||
            item.RunId != second.Id || item.Result.Name != Write.Tool || !Write.Matches(item.Call)) return "uncertain";
        if (result.GetProperty("error").ValueKind == JsonValueKind.String) return "blocked";
        return result.GetProperty("error").ValueKind == JsonValueKind.Null && result.GetProperty("path").ValueEquals(Request.Path)
            && result.GetProperty("revision").ValueEquals(NoteRequest.Hash(After)) ? "saved" : "uncertain";
    }
}
