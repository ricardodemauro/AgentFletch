using AgentFletch;
using AgentFletch.Tools.FileSystem;
using AgentFletch.Tools.Todo;

internal sealed record WorkspaceProfile(string Agent, string? TestPlan, IReadOnlyList<ITool> Readers)
{
    public bool HasAgent(string agent) => agent == Agent || agent == TestPlan;
    public bool HasBinding(string id) => id == Agent + "/" + DirectoryProfile.Route ||
        TestPlan != null && id == TestPlan + "/" + DirectoryProfile.Route;

    // Only packaged instructions for this versioned binding. No workspace discovery.
    public static AgentDefinition WithTestPlan(AgentDefinition definition)
    {
        var registration = new AgentRegistration(definition, allowedSkills: ["test-plan-v1"],
            skillRoot: Path.Combine(AppContext.BaseDirectory, "Skills"));
        return new AgentRegistry([registration]).Get(definition.Id).Definition;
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
        return new("Workspace · " + alias, plan == null ? null : "Workspace · Test plan v1 · " + alias, readers);
    }

    public static bool Reader(string? name) => name is "glob" or "grep" or "read_file";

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
