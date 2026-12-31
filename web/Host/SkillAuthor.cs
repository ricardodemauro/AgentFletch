using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;

// One reviewed scaffold. No model-controlled text, path or validator arguments.
internal sealed class SkillAuthor(string? answer = null) : IChatClient
{
    internal const string Label = "Skill Author · ddgs-docs";
    private const string Command = "Draft ddgs-docs", Artifact = "drafts/ddgs-docs/SKILL.md";
    private const string Digest = "fd5db70751996b6a86224a443231132c90127b04879d7b3d5fa6e39c50a7926c";
    private const string Blocked = "No new draft confirmed. Have the operator inspect the reserved folder and receipt. Do not retry.";
    private static readonly string Creator = Path.Join(AppContext.BaseDirectory, "Creator");
    private static readonly string Template = Load();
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

    private static bool Approved(ToolCallBlock call) => call is { CallId: "draft", Name: "write_file" } &&
        Authoring.Permitted(call.Arguments) && call.Arguments.GetProperty("content").ValueEquals(Template);

    public static bool Known(ThreadSnapshot state) => state.Invocations.Length <= 1 &&
        state.Invocations.All(i => Approved(i.Call)) && state.Messages.SelectMany(m => m.Content)
            .All(b => b is TextBlock or ToolResultBlock { CallId: "draft", Name: "write_file" } ||
                b is ToolCallBlock call && Approved(call));

    public static AgentDefinition Profile(IAgentStore store, string directory)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var parent = Path.Join(directory, "drafts");
        var root = Path.Join(parent, "ddgs-docs");
        var workspace = new AgentWorkspace(root);
        var write = FileSystemTools.Create(workspace, [new("draft", root, true)], new(FileBytes: 8192))
            .Single(t => t.Name == "write_file");
        foreach (var path in new[] { directory, parent, root })
            if (File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw new InvalidDataException("Expected private draft directories.");

        bool Granted(Guid thread) => Conversations.CatalogAgent(directory, thread) == Label;
        static bool Requested(ThreadSnapshot state, Guid run) =>
            state.Thread.AgentId == Label && state.Thread.ActiveRunId == run &&
            state.Runs is [{ Input: Command, ContinuationOf: null, DeliveryId: null }];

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
            if (!Requested(state, context.Run.RunId))
            {
                next(new SkillAuthor("No write requested. Start a new Skill Author chat with exactly `Draft ddgs-docs`."));
                return;
            }
            if (context.CallNumber == 1 && state.Invocations.IsEmpty)
            {
                next(new SkillAuthor(Available() ? null : Blocked));
                return;
            }
            if (state.Invocations is not [
                {
                    Status: InvocationStatus.Succeeded, Result:
                    { CallId: "draft", Name: "write_file", IsError: false, Details: { } details }
                } item] ||
                item.RunId != context.Run.RunId || !Approved(item.Call) ||
                details.GetProperty("error").ValueKind != JsonValueKind.Null ||
                !details.GetProperty("path").ValueEquals("SKILL.md") || !details.GetProperty("revision").ValueEquals(Digest))
            {
                next(new SkillAuthor(Blocked));
                return;
            }
            var validated = await Validate(parent, token);
            if (Granted(id))
                next(new SkillAuthor($"Created `{Artifact}`. **Draft only · not active.** " +
                    (validated ? "Validation passed at creation. Review before registration." :
                        "Validation unconfirmed. Ask the operator to inspect the draft. Do not retry.")));
        }

        var author = new AgentDefinition(Label, Instructions, new SkillAuthor(Blocked), [write],
            new(maxModelCalls: 2, maxToolCalls: 1, timeout: TimeSpan.FromSeconds(30), maxInputChars: 4000),
            (context, call) => Granted(context.ThreadId) && Approved(call),
            new AgentMiddleware(model: [Select], tool: [Reserve]));
        return new AgentRegistry([new(author, allowedSkills: ["skill-creator"], skillRoot: Creator, workspace: workspace)])
            .Get(Label).Definition;
    }

    // Host-only, after settlement and consumption of the one-shot write grant.
    // The validator reads data. No draft is imported, executed or registered.
    private static async Task<bool> Validate(string parent, CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            UseShellExecute = false,
            WorkingDirectory = Creator,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-ISB", "draft.py", "validate", parent, "ddgs-docs" }
        };
        start.Environment.Clear();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var process = Process.Start(start)!;
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                return process.ExitCode == 0 && await process.StandardOutput.ReadToEndAsync(deadline.Token) == Digest + "\n";
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
                token.ThrowIfCancellationRequested();
                return false;
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return false; }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.Tools?.Single().Name != "write_file" || !messages.Single(m => m.Role == ChatRole.System)
            .Text.StartsWith(Instructions + "\n\n## Skill: skill-creator\n", StringComparison.Ordinal))
            throw new InvalidDataException();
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
            ["content"] = Template
        };
        yield return new(ChatRole.Assistant, [new FunctionCallContent("draft", "write_file", args)])
        { FinishReason = ChatFinishReason.ToolCalls };
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type type, object? key = null) => null;
    public void Dispose() { }
}
