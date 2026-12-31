using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;

// One reviewed scaffold. No model-controlled text, path or validator arguments.
internal sealed class SkillAuthor(string? answer = null, bool propose = false, string? approvedContent = null) : IChatClient
{
    internal const string Label = "Skill Author · ddgs-docs";
    private const string Command = "Draft ddgs-docs", Artifact = "drafts/ddgs-docs/SKILL.md";
    private const string Digest = "fd5db70751996b6a86224a443231132c90127b04879d7b3d5fa6e39c50a7926c";
    private const string Blocked = "No new draft confirmed. Have the operator inspect the reserved folder and receipt. Do not retry.";
    private static readonly string Creator = Path.Join(AppContext.BaseDirectory, "Creator");
    internal static readonly string Template = Load();
    private static readonly string Instructions = Authoring.Instructions + "\n" + Authoring.Evidence;

    private static string Load()
    {
        using var source = typeof(SkillAuthor).Assembly.GetManifestResourceStream("ddgs-docs.md")!;
        using var reader = new StreamReader(source);
        var text = reader.ReadToEnd();
        if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))) != Digest)
            throw new InvalidDataException("Unreviewed skill template.");
        return text;
    }

    private static bool Approved(ToolCallBlock call, string content) => call is { CallId: "draft", Name: "write_file" } &&
        Authoring.Permitted(call.Arguments) && call.Arguments.GetProperty("content").ValueEquals(content);

    public static bool Known(ThreadSnapshot state)
    {
        var content = state.Thread.AgentId == Label ? Template : SkillProposal.Read(state)?.Content;
        return state.Invocations.Length <= 1 &&
            state.Invocations.All(i => content != null && Approved(i.Call, content)) &&
            state.Messages.SelectMany(m => m.Content).All(b => b is TextBlock ||
                content != null && (b is ToolResultBlock { CallId: "draft", Name: "write_file" } ||
                    b is ToolCallBlock call && Approved(call, content)));
    }

    internal static void CheckDirectories(string directory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var parent = Path.Join(directory, "drafts");
        foreach (var path in new[] { directory, parent, Path.Join(parent, "ddgs-docs") })
            if (new DirectoryInfo(path).LinkTarget != null ||
                File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw new InvalidDataException("Expected private draft directories.");
    }

    public static AgentDefinition Profile(IAgentStore store, string directory, SkillProposal? approval = null, Guid? ownerThread = null)
    {
        CheckDirectories(directory);
        var parent = Path.Join(directory, "drafts");
        var root = Path.Join(parent, "ddgs-docs");
        var workspace = new AgentWorkspace(root);
        var write = FileSystemTools.Create(workspace, [new("draft", root, true)], new(FileBytes: 8192))
            .Single(t => t.Name == "write_file");
        var label = approval == null ? Label : SkillProposal.Label;
        var content = approval?.Content ?? Template;
        bool Granted(Guid thread) => Conversations.CatalogAgent(directory, thread) == label &&
            (approval == null || thread == ownerThread && approval.Claim.Decision(directory, thread) == "approved");
        bool Requested(ThreadSnapshot state, Guid run) =>
            state.Thread.AgentId == label && state.Thread.ActiveRunId == run &&
            (approval == null ? state.Runs is [{ Input: Command, ContinuationOf: null, DeliveryId: null }] :
                state.PendingInputs.IsEmpty && state.Runs is [_, { Input: var command, ContinuationOf: null, DeliveryId: null } second] &&
                second.Id == run && command == approval.Command && SkillProposal.Read(state) == approval);

        // This host reservation is separate from the agent's workspace. Never clear it on
        // cancellation or failure, including a crash before the invocation checkpoint.
        var claim = Path.Join(directory, "ddgs-docs-v1.claim");
        bool Available() => !File.Exists(claim) && !Directory.EnumerateFileSystemEntries(root).Any();
        async ValueTask Reserve(ToolCallContext context, ToolNext next, CancellationToken token)
        {
            var id = context.Tool.ThreadId;
            var state = await store.ReadAsync(id, token);
            if (!Granted(id) || !Requested(state, context.Tool.RunId) || !state.Invocations.IsEmpty || !Available()) return;
            try
            {
                using var file = new FileStream(claim, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(context.Tool.RunId.ToByteArray());
                file.Flush(true);
            }
            catch (IOException) { return; }
            next();
        }

        async ValueTask Select(ModelContext context, ModelNext next, CancellationToken token)
        {
            var id = context.Run.ThreadId;
            var state = await store.ReadAsync(id, token);
            if (!Granted(id)) return;
            if (approval == null && context.CallNumber == 1 && state.Runs is [{ Input: string input, ContinuationOf: null, DeliveryId: null }] &&
                input.StartsWith("Propose ", StringComparison.OrdinalIgnoreCase))
            {
                next(new SkillAuthor(propose: true));
                return;
            }
            if (!Requested(state, context.Run.RunId))
            {
                if (approval != null) return;
                next(new SkillAuthor("No write requested. Start a new Skill Author chat with exactly `Draft ddgs-docs`."));
                return;
            }
            if (context.CallNumber == 1 && state.Invocations.IsEmpty)
            {
                next(new SkillAuthor(Available() ? null : Blocked, approvedContent: content));
                return;
            }
            if (ConfirmedRun(state, approval) != context.Run.RunId)
            {
                next(new SkillAuthor(Blocked));
                return;
            }
            var validated = await Validate(parent, token) == (approval?.Digest ?? Digest);
            if (Granted(id))
                next(new SkillAuthor($"Created `{Artifact}`. **Draft only · not active.** " +
                    (validated ? "Validation passed at creation. Review before registration." :
                        "Validation unconfirmed. Ask the operator to inspect the draft. Do not retry.")));
        }

        var author = new AgentDefinition(label, Instructions, new SkillAuthor(Blocked), [write],
            new(maxModelCalls: 2, maxToolCalls: 1, timeout: TimeSpan.FromSeconds(30), maxInputChars: 4000),
            (context, call) => Granted(context.ThreadId) && Approved(call, content),
            new AgentMiddleware(model: [Select], tool: [Reserve]));
        return new AgentRegistry([new(author, allowedSkills: ["skill-creator"], skillRoot: Creator, workspace: workspace)])
            .Get(label).Definition;
    }

    // A proposal is advice only. No tool call, claim or model-authored text goes
    // into the transcript. A fresh, explicit command still owns creation.
    private const string Preview = " Review draft to inspect the proposal. Nothing was written. " +
        "To create it, start a new Skill Author chat with exactly `Draft ddgs-docs`.";
    private const string Docs = "For public documentation, use the approved wrapper. Cite only actual relevant hits." + Preview;
    private const string Tests = "For a test plan, compare a synthetic HTTP 200 hit with a blocked HTTP 202. Never retry a challenge." + Preview;

    private sealed record Proposal(string Name, string Description, string Body, string Focus);

    // Local model only. The request selects a use case, never the validation policy.
    private static Proposal Suggest(string request)
    {
        bool Has(string term) => request.Contains(term, StringComparison.OrdinalIgnoreCase);
        var focus = Has("test") || Has("challenge") ? "tests" : Has("doc") ? "docs" : "unknown";
        var description = Has("private") ? "Find private documents." :
            "Find public documentation using the approved DDGS search wrapper.";
        return new("ddgs-docs", description, Has("metadata only") ? "" : Template.Split("\n---\n", 2)[1], focus);
    }

    private static string Assess(Proposal candidate)
    {
        const string rejected = "No approved proposal. Only the public DDGS documentation template and its tests are supported. Nothing was written.";
        if (candidate is not { Name: "ddgs-docs", Description.Length: > 0 and <= 160, Body.Length: > 0 and <= 8192 } ||
            $"---\nname: {candidate.Name}\ndescription: {candidate.Description}\n---\n{candidate.Body}" != Template)
            return rejected;
        return candidate.Focus switch { "docs" => Docs, "tests" => Tests, _ => rejected };
    }

    internal static IResult? Proposed(ThreadSnapshot state) =>
        state.Invocations.IsEmpty && state.Runs.FirstOrDefault() is
        { Status: RunStatus.Completed, Input: string input, ContinuationOf: null, DeliveryId: null } run &&
        input.StartsWith("Propose ", StringComparison.OrdinalIgnoreCase) &&
        state.Messages.Any(m => m.RunId == run.Id && m.Role == MessageRole.Assistant &&
            m.Content is [TextBlock { Text: Docs or Tests }])
            ? Results.Ok(new { status = "proposed", digest = Digest, content = Template }) : null;

    internal static Guid? ConfirmedRun(ThreadSnapshot state, SkillProposal? proposal = null)
    {
        if (state.Thread.AgentId != (proposal == null ? Label : SkillProposal.Label) ||
            state.Runs.ElementAtOrDefault(proposal == null ? 0 : 1) is not
            { ContinuationOf: null, DeliveryId: null } run || run.Input != (proposal?.Command ?? Command) ||
            state.Invocations is not [
            {
                Status: InvocationStatus.Succeeded,
                Result: { CallId: "draft", Name: "write_file", IsError: false, Details: { } details }
            } item] ||
            item.RunId != run.Id || !Approved(item.Call, proposal?.Content ?? Template) || details.ValueKind != JsonValueKind.Object ||
            !details.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Null ||
            !details.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String || !path.ValueEquals("SKILL.md") ||
            !details.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.String || !revision.ValueEquals(proposal?.Digest ?? Digest))
            return null;
        return run.Id;
    }

    // Return the pinned snapshot only. Even structurally valid replacements are untrusted.
    internal static async Task<IResult> Review(string directory, Guid run, CancellationToken token, SkillProposal? proposal = null)
    {
        var result = await Validate(Path.TrimEndingDirectorySeparator(directory), token, run);
        if (result == (proposal?.Digest ?? Digest))
            return Results.Ok(new { status = "validated", digest = result, content = proposal?.Content ?? Template, model = proposal != null });
        var status = result switch
        {
            "missing" or "invalid" or "unconfirmed" => result,
            { Length: 64 } when result.All(char.IsAsciiHexDigitLower) => "changed",
            _ => "unavailable"
        };
        return Results.Ok(new { status });
    }

    // Host-only, after settlement and consumption of the one-shot write grant.
    // The validator reads data. No draft is imported, executed or registered.
    private static async Task<string?> Validate(string parent, CancellationToken token, Guid? run = null)
    {
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            UseShellExecute = false,
            WorkingDirectory = Creator,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-ISB", "draft.py", run == null ? "validate" : "review", parent, "ddgs-docs" }
        };
        if (run.HasValue)
        {
            start.ArgumentList.Add("--claim");
            start.ArgumentList.Add(Convert.ToHexStringLower(run.Value.ToByteArray()));
        }
        start.Environment.Clear();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var process = Process.Start(start)!;
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                return process.ExitCode == 0 ? (await process.StandardOutput.ReadToEndAsync(deadline.Token)).TrimEnd('\n') : null;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return null; }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.Tools?.Single().Name != "write_file" || !messages.Single(m => m.Role == ChatRole.System)
            .Text.StartsWith(Instructions + "\n\n## Skill: skill-creator\n", StringComparison.Ordinal))
            throw new InvalidDataException();
        if (propose)
        {
            var request = messages.Single(m => m.Role == ChatRole.User).Text;
            yield return new(ChatRole.Assistant, Assess(Suggest(request))) { FinishReason = ChatFinishReason.Stop };
            yield break;
        }
        if (answer != null)
        {
            yield return new(ChatRole.Assistant, answer) { FinishReason = ChatFinishReason.Stop };
            yield break;
        }
        var args = new Dictionary<string, object?>
        {
            ["root"] = "draft",
            ["path"] = "SKILL.md",
            ["mode"] = "create",
            ["content"] = approvedContent ?? Template
        };
        yield return new(ChatRole.Assistant, [new FunctionCallContent("draft", "write_file", args)])
        { FinishReason = ChatFinishReason.ToolCalls };
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type type, object? key = null) => null;
    public void Dispose() { }
}
