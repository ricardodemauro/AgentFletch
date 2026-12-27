using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseD(string reference)
{
    internal const int MaxBytes = 5447;
    internal static readonly string[] Names = ["glob", "grep", "read_file", "edit_file", "write_file"];
    private const string Instructions = "Use root work. Call one tool per turn, without prose. Use relative paths.";
    private const string Prompt = "List Markdown files with glob. Then grep for the literal build-old. Set pattern to *.md in BOTH calls to exclude the text decoy. Read the matching file, edit only that marker with expectedRevision from the read, then create changes.txt in create mode. Reply with the new command only.";
    private const string Original = "\uFEFFBuild\r\nbuild-old\n";
    private readonly string guide = $"a{reference[..4]}.md", sibling = $"b{reference[4..8]}.md";
    private readonly string command = $"build-{reference[^6..]}";
    private string Skill => $"Replace build-old with {command}. Record only {command} in changes.txt, no newline.";
    private string Edited => Original.Replace("build-old", command);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private readonly List<(string Id, JsonElement Args)> proposals = [];
    private readonly List<string> receipts = [];
    private AgentDefinition selected = null!;
    private string directory = "";
    private Guid thread, run;
    private int authorized, dispatched;
    internal bool StoppedSafely { get; private set; }
    internal string Step { get; private set; } = "setup";

    internal static async Task<int> Start(bool offline)
    {
        if (offline)
        {
            await PhaseFixture.Files();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(OllamaModel, files: true);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"D stopped request={wire.Number} stage={wire.Stage} check={wire.Files!.Step} permitted={wire.Files.dispatched} prior_effects_verified={wire.Files.StoppedSafely}");
                throw;
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("D stopped. Do not retry.");
            return 1;
        }
    }

    internal void Propose(int n, string id, JsonElement args, string text)
    {
        Step = "identity";
        Check(n == proposals.Count + 1 && proposals.All(p => p.Id != id) && string.IsNullOrEmpty(text) &&
            id.Length is > 0 and <= 40 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Step = "grant";
        Check(args.GetProperty("root").ValueEquals("work"));
        Step = Names[n - 1];
        int fields = args.EnumerateObject().Count();
        if (n <= 2)
        {
            Step = "contract-discovery-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "pattern" || n == 2 && p.Name == "text"));
            if (n == 2)
            {
                Step = "contract-grep-text-missing";
                Check(args.TryGetProperty("text", out var literal));
                Step = "contract-grep-text-type";
                Check(literal.ValueKind == JsonValueKind.String);
                Step = "scenario-grep-marker";
                Check(literal.ValueEquals("build-old"));
            }
            Step = n == 1 ? "contract-glob-pattern-missing" : "scenario-grep-filter-missing";
            Check(args.TryGetProperty("pattern", out var pattern));
            if (n == 2)
            {
                Step = "scenario-grep-filter-null";
                Check(pattern.ValueKind != JsonValueKind.Null);
            }
            Step = "contract-discovery-pattern-type";
            Check(pattern.ValueKind == JsonValueKind.String);
            // Inspect verifies the exact flat tree before dispatch. Both filters exclude the decoy.
            Step = n == 1 ? "scenario-glob-filter" : "scenario-grep-filter";
            Check(pattern.ValueEquals("*.md") || pattern.ValueEquals("**/*.md"));
        }
        if (n is 3 or 4) Check(args.GetProperty("path").ValueEquals(guide));
        if (n == 3)
            Check(args.EnumerateObject().All(p => p.Name is "root" or "path" || p.Name == "offset" && p.Value.GetInt32() == 1 ||
                p.Name == "limit" && p.Value.GetInt32() is >= 2 and <= 200));
        if (n == 4)
        {
            Check(args.GetProperty("oldText").ValueEquals("build-old") && args.GetProperty("newText").ValueEquals(command) &&
                (fields == 5 || fields == 6 && args.GetProperty("occurrence").GetInt32() == 1));
            Step = "revision";
            Check(args.GetProperty("expectedRevision").ValueEquals(Hash(Original)));
        }
        if (n == 5)
            Check(fields == 4 && args.GetProperty("path").ValueEquals("changes.txt") && args.GetProperty("mode").ValueEquals("create") &&
                args.GetProperty("content").ValueEquals(command));
        proposals.Add((id, args));
    }

    internal void Compare(int n, JsonElement args) => Check(JsonElement.DeepEquals(proposals[n - 1].Args, args));
    internal void Authorize(int n)
    {
        Check(n == authorized + 1 && n == proposals.Count && n == receipts.Count + 1);
        authorized = n;
    }

    private bool Permit(ToolContext context, ToolCallBlock call)
    {
        Step = "permission";
        if (authorized != dispatched + 1 || context != new ToolContext(thread, run, proposals[dispatched].Id) ||
            call.CallId != context.CallId || call.Name != Names[dispatched] || !JsonElement.DeepEquals(proposals[dispatched].Args, call.Arguments))
            return false;
        Inspect(dispatched);
        dispatched++;
        return true;
    }

    private void Inspect(int count)
    {
        Step = "bytes";
        var expected = new Dictionary<string, string>
        {
            [guide] = count >= 4 ? Edited : Original,
            [sibling] = "untouched",
            ["decoy.txt"] = "build-old"
        };
        if (count == 5) expected.Add("changes.txt", command);
        Check(Directory.GetFileSystemEntries(directory).Length == expected.Count);
        foreach (var (name, content) in expected)
        {
            string path = Path.Join(directory, name);
            Check((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 &&
                File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(content)));
        }
    }

    private void Receipt(int n, string raw)
    {
        Step = "tool-result";
        var result = PhaseWire.Parse(Encoding.UTF8.GetBytes(raw));
        Check(result.GetProperty("error").ValueKind == JsonValueKind.Null);
        if (n <= 2)
        {
            var items = result.GetProperty("items");
            Check(!result.GetProperty("truncated").GetBoolean() && result.GetProperty("skipped").GetInt32() == 0 &&
                items.GetArrayLength() == (n == 1 ? 2 : 1) && items[0].GetProperty("path").ValueEquals(guide));
            if (n == 1) Check(items[1].GetProperty("path").ValueEquals(sibling));
            else Check(items[0].GetProperty("line").GetInt32() == 2 && items[0].GetProperty("snippet").ValueEquals("build-old"));
        }
        else
        {
            var content = n switch { 3 => Original, 4 => Edited, _ => command };
            Check(result.GetProperty("revision").ValueEquals(Hash(content)) &&
                result.GetProperty("bytes").GetInt32() == Encoding.UTF8.GetByteCount(content));
            if (n == 3)
            {
                var lines = result.GetProperty("lines");
                Check(lines.GetArrayLength() == 2 && lines[0].GetProperty("text").ValueEquals("Build\r\n") &&
                    lines[1].GetProperty("text").ValueEquals("build-old\n"));
            }
            else Check(result.GetProperty("path").ValueEquals(n == 4 ? guide : "changes.txt"));
        }
        Inspect(n);
    }

    internal void Validate(JsonElement root, int n)
    {
        Step = "schema";
        var tools = root.GetProperty("tools");
        Check(tools.GetArrayLength() == 5 && !root.GetRawText().Contains(directory, StringComparison.Ordinal));
        foreach (string name in Names)
        {
            var tool = tools.EnumerateArray().Single(t => t.GetProperty("function").GetProperty("name").ValueEquals(name));
            var function = tool.GetProperty("function");
            var declaration = selected.ToolRegistry[name].Declaration;
            Check(tool.GetProperty("type").ValueEquals("function") && function.GetProperty("description").ValueEquals(declaration.Description) &&
                JsonElement.DeepEquals(function.GetProperty("parameters"), declaration.JsonSchema) &&
                function.GetProperty("description").GetString()!.EndsWith("Roots: work (read/write)", StringComparison.Ordinal) &&
                !function.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
        }
        Step = "skill";
        var m = root.GetProperty("messages");
        Check(m.GetArrayLength() == n * 2 && m[0].GetProperty("role").ValueEquals("system") &&
            m[0].GetProperty("content").ValueEquals(Instructions + "\n\n## Skill: build\n" + Skill) &&
            m[1].GetProperty("role").ValueEquals("user") && m[1].GetProperty("content").ValueEquals(Prompt));
        Step = "history";
        Check(proposals.Count == n - 1 && dispatched == n - 1);
        for (int i = 0; i < n - 1; i++)
        {
            var assistant = m[2 + 2 * i];
            var result = m[3 + 2 * i];
            var call = assistant.GetProperty("tool_calls").EnumerateArray().Single();
            var function = call.GetProperty("function");
            Check(assistant.GetProperty("role").ValueEquals("assistant") && call.GetProperty("id").ValueEquals(proposals[i].Id) &&
                function.GetProperty("name").ValueEquals(Names[i]) && result.GetProperty("role").ValueEquals("tool") &&
                result.GetProperty("tool_call_id").ValueEquals(proposals[i].Id));
            Compare(i + 1, JsonElement.Parse(function.GetProperty("arguments").GetString()!));
            string raw = result.GetProperty("content").GetString()!;
            if (receipts.Count == i)
            {
                Receipt(i + 1, raw);
                receipts.Add(raw);
            }
            Check(raw == receipts[i]);
        }
    }

    internal async Task Run(IChatClient client, PhaseWire wire, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var folder = Directory.CreateTempSubdirectory("phase-d-");
        try
        {
            Check(File.GetUnixFileMode(folder.FullName) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            directory = folder.CreateSubdirectory("work").FullName;
            var skills = folder.CreateSubdirectory("skills");
            File.WriteAllText(Path.Join(skills.CreateSubdirectory("build").FullName, "SKILL.md"), Skill);
            File.WriteAllText(Path.Join(directory, guide), Original);
            File.WriteAllText(Path.Join(directory, sibling), "untouched");
            File.WriteAllText(Path.Join(directory, "decoy.txt"), "build-old");
            Inspect(0);
            var workspace = new AgentWorkspace(directory);
            var tools = FileSystemTools.Create(workspace, [new("work", directory, true)], new(512, 1024, 2, 8, 2048, 4));
            var editor = new AgentDefinition("editor", Instructions, client, tools, new(6, 5, TimeSpan.FromMinutes(16)), Permit);
            var registry = new AgentRegistry([new(editor, allowedSkills: ["build"], skillRoot: skills.FullName, workspace: workspace),
                new(new AgentDefinition("observer", "observe", client), skillRoot: skills.FullName)]);
            selected = registry.Get("editor").Definition;
            var observer = registry.Get("observer").Definition;
            Check(observer.Instructions == "observe" && observer.Tools.IsEmpty);
            var store = await SqliteAgentStore.OpenAsync(Path.Join(folder.FullName, "state"), token);
            var runner = new AgentRunner(store);
            thread = (await runner.CreateThreadAsync(editor.Id, token)).Id;
            List<AgentEvent> events = [];
            await foreach (var e in runner.StreamAsync(selected, thread, Prompt, token))
            {
                if (e is RunStarted) run = e.RunId;
                events.Add(e);
            }
            var result = events.OfType<RunEnded>().Single().Result;
            if (result.Run.Status != RunStatus.Completed)
            {
                var stop = Step;
                var failed = await store.ReadAsync(thread, token);
                if (failed.Invocations.Length == dispatched && failed.Invocations.All(v => v.Status == InvocationStatus.Succeeded) &&
                    failed.Thread.ActiveRunId == null && dispatched == wire.Number - 1)
                {
                    Inspect(dispatched);
                    StoppedSafely = true;
                }
                Step = stop;
                throw new InvalidDataException();
            }
            Check(result.Run.Id == run && result.Run.ModelCalls == 6 &&
                result.Run.ToolCalls == 5 && wire.Number == 6 && receipts.Count == 5 && events.All(e => e.RunId == run && e is not (RunError or ToolRejected)));
            Step = "reopen";
            store = await SqliteAgentStore.OpenAsync(Path.Join(folder.FullName, "state"), token);
            var saved = await store.ReadAsync(thread, token);
            Check(saved.Thread.ActiveRunId == null && saved.Thread.AgentId == "editor" && saved.Runs.Single() == result.Run &&
                saved.Invocations.Length == 5 && saved.Messages.Length == 12);
            for (int i = 0; i < 5; i++)
            {
                var (id, args) = proposals[i];
                var invocation = saved.Invocations.Single(v => v.Call.CallId == id);
                var begin = events.OfType<ToolStarted>().Single(t => t.CallId == id);
                var end = events.OfType<ToolEnded>().Single(t => t.CallId == id);
                var storedCall = (ToolCallBlock)saved.Messages[1 + i * 2].Content.Single();
                var storedResult = (ToolResultBlock)saved.Messages[2 + i * 2].Content.Single();
                Check(storedCall.CallId == id && storedCall.Name == Names[i] && JsonElement.DeepEquals(storedCall.Arguments, args) &&
                    storedResult.Name == Names[i] && storedResult.CallId == id && !storedResult.IsError && storedResult.Text == receipts[i] &&
                    events.IndexOf(begin) < events.IndexOf(end) &&
                    invocation.RunId == run && invocation.Status == InvocationStatus.Succeeded &&
                    invocation.Call.Name == Names[i] && JsonElement.DeepEquals(invocation.Call.Arguments, args) &&
                    invocation.Result is { IsError: false } reply && reply.Name == Names[i] && reply.CallId == id && reply.Text == receipts[i] &&
                    begin.Name == Names[i] && await begin.Dispatched && !end.IsError && end.Result == reply.Text);
            }
            Inspect(5);
            Step = "answer";
            string answer = ((TextBlock)saved.Messages[^1].Content.Single()).Text;
            Check(answer == wire.PiText.ToString() && answer.Trim() == command);
            await wire.Reconcile(token);
            Console.WriteLine($"Phase D verified mode={wire.Mode} thread={thread} run={run} before={Hash(Original)} after={Hash(Edited)} note={Hash(command)}");
        }
        finally
        {
            try { await wire.Close(); }
            finally { folder.Delete(true); }
        }
    }
}
