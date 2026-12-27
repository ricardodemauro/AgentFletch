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
    internal const int MaxBytes = 16384;
    internal static readonly string[] Names = ["glob", "grep", "read_file", "edit_file", "write_file"];
    private const string Instructions = "Use root work. Call one tool per turn, without prose. Use relative paths.";
    private const string Prompt = "Find the Markdown (.md) document containing build-old. Ignore the .txt decoy even if it matches. Read the Markdown file with read_file. Use edit_file to replace only build-old with the skill command, passing expectedRevision from that read. Then use write_file to create changes.txt in create mode. Leave all other files unchanged. Reply with the new command only.";
    private const string Original = "\uFEFFBuild\r\nbuild-old\n";
    private readonly string guide = $"a{reference[..4]}.md", sibling = $"b{reference[4..8]}.md";
    private readonly string command = $"build-{reference[^6..]}";
    private string Skill => $"Replace build-old with {command}. Record only {command} in changes.txt, no newline.";
    private string Edited => Original.Replace("build-old", command);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private readonly List<(string Id, string Name, JsonElement Args)> proposals = [];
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

    internal string? CurrentTool { get; private set; }
    private bool readTarget, edited, written;

    internal void Select(JsonElement name)
    {
        Step = "tool-name";
        Check(CurrentTool == null);
        CurrentTool = Names.Single(n => name.ValueEquals(n));
    }

    internal void Propose(int n, string id, JsonElement args, string text)
    {
        Step = "identity";
        Check(n == proposals.Count + 1 && proposals.All(p => p.Id != id) && string.IsNullOrEmpty(text) &&
            id.Length is > 0 and <= 40 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Step = "grant";
        Check(args.GetProperty("root").ValueEquals("work"));
        string name = CurrentTool!;
        Step = name;
        if (name is "glob" or "grep")
        {
            Step = "contract-discovery-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "pattern" || name == "grep" && p.Name == "text"));
            if (name == "grep")
            {
                Step = "contract-grep-text-missing";
                Check(args.TryGetProperty("text", out var literal));
                Step = "contract-grep-text-type";
                Check(literal.ValueKind == JsonValueKind.String);
            }
            Step = "contract-discovery-pattern-type";
            bool supplied = args.TryGetProperty("pattern", out var pattern);
            Check(pattern.ValueKind == JsonValueKind.String || name == "grep" && (!supplied || pattern.ValueKind == JsonValueKind.Null));
            Console.WriteLine($"D tool={name} filter={pattern.ValueKind}");
        }
        else if (name == "read_file")
        {
            Check(Tree().ContainsKey(args.GetProperty("path").GetString()!) &&
                args.EnumerateObject().All(p => p.Name is "root" or "path" ||
                    p.Name == "offset" && p.Value.GetInt32() >= 1 ||
                    p.Name == "limit" && p.Value.GetInt32() is >= 1 and <= 200));
        }
        else if (name == "edit_file")
        {
            Check(readTarget && !edited && args.GetProperty("path").ValueEquals(guide) &&
                args.GetProperty("oldText").ValueEquals("build-old") && args.GetProperty("newText").ValueEquals(command) &&
                args.EnumerateObject().All(p => p.Name is "root" or "path" or "expectedRevision" or "oldText" or "newText" ||
                    p.Name == "occurrence" && (p.Value.ValueKind == JsonValueKind.Null || p.Value.GetInt32() == 1)));
            Step = "revision";
            Check(args.GetProperty("expectedRevision").ValueEquals(Hash(Original)));
        }
        else
        {
            Step = "write-order";
            Check(name == "write_file" && edited && !written);
            Step = "write-path";
            Check(args.GetProperty("path").ValueEquals("changes.txt"));
            Step = "write-mode";
            Check(args.GetProperty("mode").ValueEquals("create"));
            Step = "write-content";
            Check(args.GetProperty("content").ValueEquals(command));
            Step = "write-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "path" or "mode" or "content" or "expectedRevision"));
            Step = "write-create-revision";
            Check(!args.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind == JsonValueKind.Null);
        }
        proposals.Add((id, name, args));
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
            call.CallId != context.CallId || call.Name != proposals[dispatched].Name || !JsonElement.DeepEquals(proposals[dispatched].Args, call.Arguments))
            return false;
        Inspect();
        dispatched++;
        return true;
    }

    private Dictionary<string, string> Tree()
    {
        var expected = new Dictionary<string, string>
        {
            [guide] = edited ? Edited : Original,
            [sibling] = "untouched",
            ["decoy.txt"] = "build-old"
        };
        if (written) expected.Add("changes.txt", command);
        return expected;
    }

    private void Inspect()
    {
        Step = "bytes";
        var expected = Tree();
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
        var (_, name, args) = proposals[n - 1];
        var tree = Tree();
        if (name is "glob" or "grep")
        {
            Check(!result.GetProperty("truncated").GetBoolean() && result.GetProperty("skipped").GetInt32() == 0);
            foreach (var hit in result.GetProperty("items").EnumerateArray())
            {
                var file = tree[hit.GetProperty("path").GetString()!];
                Check(hit.GetProperty("kind").ValueEquals("file"));
                if (name == "grep")
                {
                    string line = Lines(file)[hit.GetProperty("line").GetInt32() - 1].TrimEnd('\r', '\n');
                    Check(hit.GetProperty("snippet").ValueEquals(line) && line.Contains(args.GetProperty("text").GetString()!, StringComparison.Ordinal));
                }
            }
        }
        else
        {
            string path = args.GetProperty("path").GetString()!;
            string content = name switch { "read_file" => tree[path], "edit_file" => Edited, _ => command };
            Check(result.GetProperty("revision").ValueEquals(Hash(content)) &&
                result.GetProperty("bytes").GetInt32() == Encoding.UTF8.GetByteCount(content));
            if (name == "read_file")
            {
                string[] lines = Lines(content);
                Check(result.GetProperty("totalLines").GetInt32() == lines.Length);
                foreach (var line in result.GetProperty("lines").EnumerateArray())
                {
                    int number = line.GetProperty("number").GetInt32();
                    Check(line.GetProperty("text").ValueEquals(lines[number - 1]));
                    if (path == guide && !edited && number == 2) readTarget = true;
                }
            }
            else
            {
                Check(result.GetProperty("path").ValueEquals(path));
                if (name == "edit_file") edited = true;
                else written = true;
            }
        }
        Inspect();
        Console.WriteLine($"D verified receipt={n} tool={name}");

        static string[] Lines(string content) => content.StartsWith('\uFEFF')
            ? ["Build\r\n", content["\uFEFFBuild\r\n".Length..]] : [content];
    }

    internal void Validate(JsonElement root, int n)
    {
        CurrentTool = null;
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
                function.GetProperty("name").ValueEquals(proposals[i].Name) && result.GetProperty("role").ValueEquals("tool") &&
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
            Inspect();
            var workspace = new AgentWorkspace(directory);
            var tools = FileSystemTools.Create(workspace, [new("work", directory, true)], new(512, 1024, 2, 8, 2048, 4));
            var editor = new AgentDefinition("editor", Instructions, client, tools, new(wire.PostLimit, wire.PostLimit - 1, TimeSpan.FromMinutes(16)), Permit);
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
                    Inspect();
                    StoppedSafely = true;
                }
                Step = stop;
                throw new InvalidDataException();
            }
            await wire.Reconcile(token);
            Step = "objective";
            Check(readTarget && edited && written && dispatched == proposals.Count && dispatched == receipts.Count &&
                result.Run.Id == run && result.Run.ModelCalls == wire.Number && wire.Number == dispatched + 1 &&
                result.Run.ToolCalls == dispatched && events.All(e => e.RunId == run && e is not (RunError or ToolRejected)));
            Step = "reopen";
            store = await SqliteAgentStore.OpenAsync(Path.Join(folder.FullName, "state"), token);
            var saved = await store.ReadAsync(thread, token);
            Check(saved.Thread.ActiveRunId == null && saved.Thread.AgentId == "editor" && saved.Runs.Single() == result.Run &&
                saved.Invocations.Length == dispatched && saved.Messages.Length == wire.Number * 2);
            for (int i = 0; i < dispatched; i++)
            {
                var (id, name, args) = proposals[i];
                var invocation = saved.Invocations.Single(v => v.Call.CallId == id);
                var begin = events.OfType<ToolStarted>().Single(t => t.CallId == id);
                var end = events.OfType<ToolEnded>().Single(t => t.CallId == id);
                var storedCall = (ToolCallBlock)saved.Messages[1 + i * 2].Content.Single();
                var storedResult = (ToolResultBlock)saved.Messages[2 + i * 2].Content.Single();
                Check(storedCall.CallId == id && storedCall.Name == name && JsonElement.DeepEquals(storedCall.Arguments, args) &&
                    storedResult.Name == name && storedResult.CallId == id && !storedResult.IsError && storedResult.Text == receipts[i] &&
                    events.IndexOf(begin) < events.IndexOf(end) &&
                    invocation.RunId == run && invocation.Status == InvocationStatus.Succeeded &&
                    invocation.Call.Name == name && JsonElement.DeepEquals(invocation.Call.Arguments, args) &&
                    invocation.Result is { IsError: false } reply && reply.Name == name && reply.CallId == id && reply.Text == receipts[i] &&
                    begin.Name == name && await begin.Dispatched && !end.IsError && end.Result == reply.Text);
            }
            Inspect();
            Step = "answer";
            string answer = ((TextBlock)saved.Messages[^1].Content.Single()).Text;
            Check(answer == wire.PiText.ToString() && answer.Trim() == command);
            Console.WriteLine($"Phase D verified mode={wire.Mode} tools={string.Join(',', proposals.Select(p => p.Name))} thread={thread} run={run} before={Hash(Original)} after={Hash(Edited)} note={Hash(command)}");
        }
        finally
        {
            try { await wire.Close(); }
            finally { folder.Delete(true); }
        }
    }
}
