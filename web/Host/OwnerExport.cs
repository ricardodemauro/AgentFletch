using AgentFletch;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;
using System.Text.Json;

// Dedicated, immutable operator export. Never derived from named agent grants.
internal sealed class OwnerExport
{
    internal string? ReviewRoot { get; }

    internal static OwnerExport OneFile(string directory, string revision) =>
        new(directory, "manual:" + revision + ":", true);

    public string Alias { get; }
    public string[] Skills { get; }
    public Guid Generation { get; } = Guid.NewGuid();
    private readonly string parent;

    public static OwnerExport? Load(string directory) =>
        Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_EXPORT") is string config
            ? new(directory, config) : null;

    private OwnerExport(string directory, string config, bool oneFile = false)
    {
        if (!OperatingSystem.IsLinux() || config.Split(':') is not [var alias, var revision, var recipes] ||
            !Guid.TryParseExact(revision, "N", out var id) || id == Guid.Empty || id.ToString("N") != revision)
            throw new InvalidDataException("Invalid local reader export.");
        Alias = alias;
        Skills = recipes.Length == 0 ? [] : recipes.Split(',');
        if (Skills.Any(s => s is not ("project-brief-v1" or "test-plan-v1")))
            throw new InvalidDataException("Unknown reader recipe.");
        _ = new AgentReadScope(alias, ["read_file"], Skills);
        parent = Path.Join(directory, "owner-exports", revision);
        var workspace = new AgentWorkspace(Path.Join(parent, Alias));
        if (oneFile)
        {
            ReviewRoot = workspace.Root!;
            Linux.PrivateRoot(ReviewRoot);
            return;
        }
        _ = FileSystemTools.Create(workspace, [new("project", workspace.Root!)], RevisionReaders.Limits);
        _ = WorkspaceAgents.Roots(Skills);
    }

    public AgentReadScope Select(string alias, string skill)
    {
        if (alias != "" && alias != Alias || skill != "" && !Skills.Contains(skill))
            throw new ArgumentException();
        return new(alias == "" ? null : alias, alias == "" ? [] : ["read_file"], skill == "" ? [] : [skill]);
    }

    public async Task<AgentRegistration> Bind(IAgentRevisionStore store, AgentRevision row, CancellationToken lifetime)
    {
        var selection = row.ReadScope!;
        var (local, shared) = WorkspaceAgents.Roots(Skills);
        return await RevisionReaders.ResolveAsync(store, row.Binding, new ReaderClient(selection),
            candidate => candidate.Id == row.Id && candidate.ProfileId == row.ProfileId &&
                candidate.Binding == row.Binding && !lifetime.IsCancellationRequested,
            selection.Alias == null ? null : Alias, parent, ["read_file"],
            Skills.Select(id => new SkillSummary(id, "Local instruction preview")), local, shared, CancellationToken.None);
    }

    // A completed invocation can still be a typed refusal. Use only a confirmed
    // owner-requested basename, never the preview text or a rejected path.
    public static string FileTitle(ThreadSnapshot state)
    {
        var completed = state.Runs.Where(r => r.Status == RunStatus.Completed).ToDictionary(r => r.Id);
        foreach (var invocation in state.Invocations)
        {
            if (invocation is not
                {
                    Status: InvocationStatus.Succeeded, Call.Name: "read_file",
                    Result: { IsError: false, Name: "read_file" } result
                } ||
                invocation.Call.CallId != result.CallId || !completed.TryGetValue(invocation.RunId, out var run) ||
                !invocation.Call.Arguments.TryGetProperty("path", out var path) ||
                path.ValueKind != JsonValueKind.String || run.Input != "read " + path.GetString()) continue;
            try
            {
                var page = JsonElement.Parse(result.Text);
                if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.Null && page.TryGetProperty("lines", out var lines) &&
                    lines.ValueKind == JsonValueKind.Array)
                    return "Read " + Path.GetFileName(path.GetString());
            }
            catch (JsonException) { /* Unknown history cannot establish a read. */ }
        }
        return "File reader";
    }

    public static bool Known(ThreadSnapshot state, AgentReadScope scope)
    {
        bool Allowed(string name) => scope.Readers.Contains(name) ||
            !scope.Skills.IsEmpty && name == "load_skill";
        return state.Invocations.All(i => Allowed(i.Call.Name)) &&
            state.Messages.SelectMany(m => m.Content).All(b => b is TextBlock ||
                b is ToolCallBlock call && Allowed(call.Name) || b is ToolResultBlock result && Allowed(result.Name));
    }
}

// One explicit command, one typed call. Never interpret file text or a recipe as a command.
internal sealed class ReaderClient(AgentReadScope selection) : LocalControlClient
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var last = messages.Last();
        static Task<ChatResponse> Say(string text) => Task.FromResult(new ChatResponse(
            new ChatMessage(ChatRole.Assistant, text))
        { FinishReason = ChatFinishReason.Stop });
        static Task<ChatResponse> Call(string name, Dictionary<string, object?> args) => Task.FromResult(
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
            { FinishReason = ChatFinishReason.ToolCalls });

        if (last.Role == ChatRole.User)
        {
            if (last.Text == "skill" && selection.Skills is [var id])
                return Call("load_skill", new() { ["skill_id"] = id });
            if (last.Text.StartsWith("read ", StringComparison.Ordinal) && selection.Alias != null)
                return Call("read_file", new() { ["root"] = "project", ["path"] = last.Text[5..], ["limit"] = 20 });
            return Say("Command unavailable. Check this agent’s access before starting a new chat.");
        }
        if (last.Role == ChatRole.Tool && last.Contents.SingleOrDefault() is FunctionResultContent { Result: string json })
        {
            var result = JsonElement.Parse(json);
            if (result.TryGetProperty("instructions", out var text) && selection.Skills is [var skill] &&
                result.GetProperty("skillId").GetString() == skill)
                return Say($"Loaded {skill}\n" + text.GetString());
            if (result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Null)
            {
                var lines = result.GetProperty("lines").EnumerateArray().Select(l =>
                    $"{l.GetProperty("number")}. {l.GetProperty("text")}");
                return Say($"File preview · {result.GetProperty("totalLines")} lines in file\n" + string.Join('\n', lines));
            }
        }
        return Say("Not read. Check the file name and access. Only small, safe text files are supported.");
    }
}
