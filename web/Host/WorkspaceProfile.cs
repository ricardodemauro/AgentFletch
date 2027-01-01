using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.FileSystem;
using AgentFletch.Tools.Todo;

internal sealed record WorkspaceProfile(string Alias, IReadOnlyDictionary<string, string[]> Choices, IReadOnlyList<ITool> Readers, IReadOnlyList<ReviewEdge> Edges)
{
    public bool HasAgent(string agent) => Choices.ContainsKey(agent);

    // Retired named grants can show owner history for this workspace only.
    public bool HasBinding(string id)
    {
        const string suffix = "/" + DirectoryProfile.Route;
        if (!id.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var agent = id[..^suffix.Length];
        return HasAgent(agent) || WorkspaceAgents.Named(agent, Alias);
    }

    public static WorkspaceProfile? Load(string directory)
    {
        var alias = Environment.GetEnvironmentVariable("AGENTFLETCH_WORKSPACE");
        var plan = Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_PLAN");
        if (plan != null && plan != alias)
            throw new InvalidOperationException("Test plan requires the selected Personal workspace alias.");
        if (alias == null) return null;
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_PERSONAL") != "1" ||
            alias.Length is < 1 or > 24 || alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidOperationException("Expected a named Personal workspace.");

        if (!OperatingSystem.IsLinux() || File.GetUnixFileMode(directory) !=
            (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new InvalidOperationException("Use a private Linux data directory (0700).");
        var workspace = new AgentWorkspace(Path.Combine(directory, "workspaces", alias));
        var readers = FileSystemTools.Create(workspace, [new("project", workspace.Root!)],
            new(FileBytes: 65536, ResultBytes: 4096, Depth: 5, Entries: 200, ScanBytes: 524288, Results: 20));
        return new(alias, WorkspaceAgents.Load(directory, alias, plan != null, out var edges), readers, edges);
    }

    public static bool Reader(string? name) => name is "glob" or "grep" or "read_file";

    // A completed invocation can return a typed refusal. Never project result text,
    // paths or an unrecognized error value into the owner's receipt card.
    public static string Outcome(ToolInvocation invocation)
    {
        const string unknown = "Outcome unavailable";
        if (invocation.Result is not { IsError: false, Details: { } data } result ||
            result.CallId != invocation.Call.CallId || result.Name != invocation.Call.Name ||
            data.ValueKind != JsonValueKind.Object) return unknown;
        if (result.Name == TodoTool.ToolName)
        {
            if (!data.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String)
                return unknown;
            return outcome.GetString() switch
            {
                "applied" => "Checklist updated",
                "unchanged" => "Checklist unchanged",
                "invalid" => "Invalid list · No change",
                "conflict" => "Version conflict · No change",
                _ => unknown
            };
        }
        if (!Reader(result.Name) || !data.TryGetProperty("error", out var error)) return unknown;
        if (error.ValueKind == JsonValueKind.Null)
            return result.Name == "read_file" ? "Read completed" : "Search completed";
        if (error.ValueKind != JsonValueKind.String) return unknown;
        return error.GetString() switch
        {
            "denied" => "Access denied",
            "invalid_argument" => "Invalid arguments",
            "not_found" => "Not found",
            "limit_exceeded" => "Limit exceeded",
            "unsupported" => "Unsupported file",
            _ => "Read failed"
        };
    }

    public static bool Known(ThreadSnapshot state)
    {
        static bool Allowed(string name) => Reader(name) || name == TodoTool.ToolName;
        return state.Invocations.All(i => Allowed(i.Call.Name)) &&
            state.Messages.SelectMany(m => m.Content).All(b => b is TextBlock ||
                b is ToolCallBlock call && Allowed(call.Name) || b is ToolResultBlock result && Allowed(result.Name));
    }

    // Only the original owner input grants a single checklist replacement.
    // Neither later steering nor file data can opt an active run in.
    public static bool CanPlan(ThreadSnapshot state, Guid run) =>
        state.Thread.ActiveRunId == run &&
        state.Runs.SingleOrDefault(r => r.Id == run) is { DeliveryId: null, ContinuationOf: null } active &&
        active.Input.StartsWith("[plan] ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(active.Input[7..]) &&
        !state.Invocations.Any(i => i.RunId == run && i.Call.Name == TodoTool.ToolName);

    public static ToolMiddleware Guard(IAgentStore store) => async (context, next, token) =>
    {
        if (Reader(context.Call.Name) || context.Call.Name == TodoTool.ToolName &&
            CanPlan(await store.ReadAsync(context.Tool.ThreadId, token), context.Tool.RunId))
            next();
    };
}
