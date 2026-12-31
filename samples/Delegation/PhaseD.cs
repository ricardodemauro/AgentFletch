using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseD(string reference, string? task)
{
    private readonly CreatorAcceptance? creator = task == CreatorAcceptance.TaskName ? new() : null;
    private string Root => creator == null ? "work" : "draft";
    private string WritePath => creator == null ? "changes.txt" : "SKILL.md";
    private string WriteContent => creator?.Content ?? command;
    internal const string Integrated = "integrated";
    internal static int ByteLimit(string? task) => task == Integrated ? 5447 : 16384;
    internal void CheckSize(int bytes)
    {
        if (bytes <= ByteLimit(task)) return;
        Step = "request-size";
        throw new InvalidDataException();
    }

    internal static readonly string[] Names = ["glob", "grep", "read_file", "edit_file", "write_file"];
    private const string Instructions = "Use root work and plain relative filenames without ./ prefixes. Call one tool per turn.";
    internal static int Limit(string? task) => task switch
    {
        null => 8,
        Integrated => 6,
        "edit_file" => 3,
        "glob" or "grep" or "read_file" or "write_file" or CreatorAcceptance.TaskName => 2,
        _ => throw new InvalidDataException()
    };

    private readonly string[] allowed = task switch
    {
        null or Integrated => Names,
        CreatorAcceptance.TaskName => ["write_file"],
        "edit_file" => ["read_file", "edit_file"],
        _ => [task]
    };
    private bool Writable => task is null or Integrated or "edit_file" or "write_file";
    private string Prompt => creator != null ? CreatorAcceptance.Brief : task switch
    {
        Integrated => "Use each tool once with declared arguments only. Inventory Markdown via glob. Find build-old via grep (root, text, optional pattern). Ignore .txt. Read the match and use its revision for the skill edit. Create changes.txt in create mode without expectedRevision. Preserve other bytes. Report the new command.",
        "glob" => "Use glob to list the Markdown files in work. Report both .md filenames.",
        "grep" => "Use grep to find the literal build-old in work. Its fields are root, text and optional pattern. Report the matching Markdown filename. Ignore .txt matches.",
        "read_file" => $"Read {guide} in work with read_file. Report the command on line 2.",
        "edit_file" => $"Read {guide} in work. Use edit_file to replace build-old with the skill command. Use the revision from read_file as expectedRevision. Report the new command.",
        "write_file" => "Use write_file in work to create changes.txt. Use mode create. Omit expectedRevision or use null, never an empty string. The content must be only the skill command without a newline. Report the command.",
        _ => "Find the Markdown (.md) file containing build-old. Ignore the .txt decoy. Read the matching line with read_file before using edit_file. Pass expectedRevision from that read and replace only build-old with the skill command. Independently use write_file with mode create and path changes.txt. Its entire content must be the same command, no newline or spaces. Omit expectedRevision for create. Both changes are required in either order. Preserve all other bytes and files. Report the new command when done. Use only declared fields. For discovery, glob accepts root and pattern. grep accepts root, text and optional pattern."
    };
    private string Original => task == "read_file" ? $"\uFEFFBuild\r\n{command}\n" : "\uFEFFBuild\r\nbuild-old\n";
    private readonly string guide = $"a{reference[..4]}.md", sibling = $"b{reference[4..8]}.md";
    private readonly string command = $"build-{reference[^6..]}";
    private string Skill => task switch
    {
        "edit_file" => $"Replace build-old with {command}.",
        "write_file" => $"Record only {command} in changes.txt, no newline.",
        _ => $"Replace build-old with {command}. Record only {command} in changes.txt, no newline."
    };
    private string Edited => Original.Replace("build-old", command);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private readonly List<(string Id, string Name, JsonElement Args, string Text)> proposals = [];
    private readonly List<string> receipts = [];
    private AgentDefinition selected = null!;
    private string directory = "";
    private Guid thread, run;
    private int authorized, dispatched;
    internal bool StoppedSafely { get; private set; }
    internal string Step { get; private set; } = "setup";

    // Never report the preceding request's history check as an SSE failure.
    internal string Failure(PhaseWire wire)
    {
        var check = wire.StreamCheck is StreamGate.None or StreamGate.Contract ? Step : "stream";
        return $"D stopped request={wire.Number} stage={wire.Stage} check={check} stream={wire.StreamCheck} finish={wire.Terminal} permitted={dispatched} prior_effects_verified={StoppedSafely}";
    }

    internal static async Task<int> Start(string? model)
    {
        if (model == null)
        {
            await PhaseFixture.Files();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(model, files: true);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine(wire.Files!.Failure(wire));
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
        CurrentTool = allowed.SingleOrDefault(n => name.ValueEquals(n));
        Check(CurrentTool != null);
        Console.WriteLine($"D proposal tool={CurrentTool}");
    }

    internal void Propose(int n, string id, JsonElement args, string text)
    {
        Step = "identity";
        Check(n == proposals.Count + 1 && proposals.All(p => p.Id != id) &&
            !string.IsNullOrWhiteSpace(id) && id.Length <= 1024 && !id.Any(char.IsControl));
        Step = "grant";
        Check(args.GetProperty("root").ValueEquals(Root));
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
            Step = "read-path";
            Check(Tree().ContainsKey(args.GetProperty("path").GetString()!));
            Step = "read-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "path" or "offset" or "limit"));
            Step = "read-offset";
            Check(!args.TryGetProperty("offset", out var offset) || offset.GetInt32() >= 1);
            Step = "read-limit";
            Check(!args.TryGetProperty("limit", out var limit) || limit.GetInt32() is >= 1 and <= 200);
        }
        else if (name == "edit_file")
        {
            Step = "edit-before-read";
            Check(readTarget);
            Step = "edit-duplicate";
            Check(!edited);
            Step = "edit-path";
            Check(args.GetProperty("path").ValueEquals(guide));
            Step = "edit-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "path" or "expectedRevision" or "oldText" or "newText" or "occurrence"));
            Step = "revision";
            Check(args.GetProperty("expectedRevision").ValueEquals(Hash(Original)));
            CheckReplacement(args);
        }
        else
        {
            Step = "write-duplicate";
            Check(name == "write_file" && !written);
            Step = "write-path";
            Check(args.GetProperty("path").ValueEquals(WritePath));
            Step = "write-mode";
            Check(args.GetProperty("mode").ValueEquals("create"));
            Step = "write-content";
            if (creator == null) Check(args.GetProperty("content").ValueEquals(command));
            else
            {
                Step = "draft-contract";
                Check(n == 1 && Authoring.Permitted(args));
                creator.Accept(args.GetProperty("content").GetString()!);
            }
            Step = "write-extra-field";
            Check(args.EnumerateObject().All(p => p.Name is "root" or "path" or "mode" or "content" or "expectedRevision"));
            Step = "write-create-revision";
            Check(!args.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind == JsonValueKind.Null);
        }
        proposals.Add((id, name, args, text));
    }

    // Match the native ordinal, non-overlapping edit semantics on the BOM-free document.
    // Allow context around the marker only when the entire resulting file is exact.
    private void CheckReplacement(JsonElement args)
    {
        Step = "edit-old-text";
        string oldText = args.GetProperty("oldText").GetString()!;
        Check(!string.IsNullOrEmpty(oldText));
        Step = "edit-occurrence";
        int? occurrence = args.TryGetProperty("occurrence", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32() : null;
        string source = Original[1..];
        Check(occurrence == null || occurrence > 0 && occurrence <= source.Length);
        int start = 0;
        for (int i = 0; i < (occurrence ?? 1); i++)
        {
            int match = source.IndexOf(oldText, start, StringComparison.Ordinal);
            Check(match >= 0);
            start = match + oldText.Length;
        }
        Step = "edit-ambiguous";
        Check(occurrence != null || source.IndexOf(oldText, start - oldText.Length + 1, StringComparison.Ordinal) < 0);
        Step = "edit-result";
        var replacement = args.GetProperty("newText");
        Check(replacement.ValueKind == JsonValueKind.String &&
            source[..(start - oldText.Length)] + replacement.GetString() + source[start..] == Edited[1..]);
    }

    internal void Compare(int n, JsonElement args)
    {
        Step = "argument-correlation";
        Check(JsonElement.DeepEquals(proposals[n - 1].Args, args));
    }

    internal void Authorize(int n)
    {
        Step = "authorization";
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
        if (creator != null)
        {
            Step = "draft-tree";
            creator.Inspect(directory, written);
            return;
        }
        var expected = Tree();
        Step = "tree-size";
        Check(Directory.GetFileSystemEntries(directory).Length == expected.Count);
        foreach (var (name, content) in expected)
        {
            string path = Path.Join(directory, name);
            Step = "file-type";
            Check((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0);
            Step = "file-bytes";
            Check(File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(content)));
        }
    }

    private void Receipt(int n, string raw)
    {
        Step = "native-result";
        var result = PhaseWire.Parse(Encoding.UTF8.GetBytes(raw));
        Check(result.GetProperty("error").ValueKind == JsonValueKind.Null);
        var (_, name, args, _) = proposals[n - 1];
        var tree = Tree();
        if (name is "glob" or "grep")
        {
            Step = "discovery-bounds";
            Check(!result.GetProperty("truncated").GetBoolean() && result.GetProperty("skipped").GetInt32() == 0);
            var items = result.GetProperty("items");
            if (task is "glob" or "grep" or Integrated)
            {
                Step = "discovery-objective";
                var paths = items.EnumerateArray().Select(hit => hit.GetProperty("path").GetString()).ToArray();
                Check(paths.Contains(guide) && (name != "glob" || paths.Contains(sibling)));
            }
            foreach (var hit in items.EnumerateArray())
            {
                Step = "discovery-path";
                var file = tree[hit.GetProperty("path").GetString()!];
                Check(hit.GetProperty("kind").ValueEquals("file"));
                if (name == "grep")
                {
                    Step = "grep-hit";
                    string line = Lines(file)[hit.GetProperty("line").GetInt32() - 1].TrimEnd('\r', '\n');
                    if (task is ("grep" or Integrated) && hit.GetProperty("path").ValueEquals(guide))
                        Check(line == "build-old");
                    Check(hit.GetProperty("snippet").ValueEquals(line) && line.Contains(args.GetProperty("text").GetString()!, StringComparison.Ordinal));
                }
            }
        }
        else
        {
            string path = args.GetProperty("path").GetString()!;
            string content = name switch { "read_file" => tree[path], "edit_file" => Edited, _ => WriteContent };
            Step = "receipt-revision";
            Check(result.GetProperty("revision").ValueEquals(Hash(content)));
            Step = "receipt-bytes";
            Check(result.GetProperty("bytes").GetInt32() == Encoding.UTF8.GetByteCount(content));
            if (name == "read_file")
            {
                string[] lines = Lines(content);
                Step = "read-total";
                Check(result.GetProperty("totalLines").GetInt32() == lines.Length);
                foreach (var line in result.GetProperty("lines").EnumerateArray())
                {
                    Step = "read-line";
                    int number = line.GetProperty("number").GetInt32();
                    Check(line.GetProperty("text").ValueEquals(lines[number - 1]));
                    if (path == guide && !edited && number == 2) readTarget = true;
                }
            }
            else
            {
                Step = "receipt-path";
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
        Check(tools.GetArrayLength() == allowed.Length && !root.GetRawText().Contains(directory, StringComparison.Ordinal));
        foreach (string name in allowed)
        {
            var tool = tools.EnumerateArray().Single(t => t.GetProperty("function").GetProperty("name").ValueEquals(name));
            var function = tool.GetProperty("function");
            var declaration = selected.ToolRegistry[name].Declaration;
            Step = "native-schema";
            Check(tool.GetProperty("type").ValueEquals("function") && function.GetProperty("description").ValueEquals(declaration.Description) &&
                JsonElement.DeepEquals(function.GetProperty("parameters"), declaration.JsonSchema) &&
                function.GetProperty("description").GetString()!.EndsWith(creator != null ? "Roots: draft (read/write)" : Writable ? "Roots: work (read/write)" : "Roots: work (read)", StringComparison.Ordinal) &&
                !function.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
        }
        Step = "skill";
        var m = root.GetProperty("messages");
        Check(m.GetArrayLength() == n * 2 && m[0].GetProperty("role").ValueEquals("system") &&
            m[0].GetProperty("content").ValueEquals(creator != null ? SystemText("author", creator.SystemMessage) : SystemText("editor", Writable ? Instructions + "\n\n## Skill: build\n" + Skill : Instructions)) &&
            m[1].GetProperty("role").ValueEquals("user") && m[1].GetProperty("content").ValueEquals(Prompt));
        Step = "history";
        Check(proposals.Count == n - 1 && dispatched == n - 1);
        for (int i = 0; i < n - 1; i++)
        {
            var assistant = m[2 + 2 * i];
            var result = m[3 + 2 * i];
            Step = "history-text";
            var priorText = assistant.TryGetProperty("content", out var content) ? content.GetString() : null;
            Check((priorText ?? "") == proposals[i].Text);
            Step = "history-call";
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
            Step = "history-result";
            Check(raw == receipts[i]);
        }
    }

    internal async Task Run(IChatClient client, PhaseWire wire, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var folder = Directory.CreateTempSubdirectory("phase-d-");
        try
        {
            Step = "private-directory";
            Check(File.GetUnixFileMode(folder.FullName) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            if (creator != null)
            {
                Step = "draft-reservation";
                directory = creator.Reserve(folder, wire.Mode == "offline");
                selected = creator.Bind(directory, client, Permit);
            }
            else
            {
                directory = folder.CreateSubdirectory("work").FullName;
                var skills = folder.CreateSubdirectory("skills");
                File.WriteAllText(Path.Join(skills.CreateSubdirectory("build").FullName, "SKILL.md"), Skill);
                File.WriteAllText(Path.Join(directory, guide), Original);
                File.WriteAllText(Path.Join(directory, sibling), "untouched");
                File.WriteAllText(Path.Join(directory, "decoy.txt"), "build-old");
                Inspect();
                var workspace = new AgentWorkspace(directory);
                // Discovery marks the limit itself truncated. Four files contain at most five lines.
                var tools = FileSystemTools.Create(workspace, [new("work", directory, Writable)], new(512, 1024, 2, 8, 2048, 6))
                    .Where(tool => allowed.Contains(tool.Name));
                var editor = new AgentDefinition("editor", Instructions, client, tools, new(wire.PostLimit, wire.PostLimit - 1, TimeSpan.FromMinutes(16)), Permit);
                var registry = new AgentRegistry([new(editor, allowedSkills: Writable ? ["build"] : [], skillRoot: skills.FullName, workspace: workspace),
                    new(new AgentDefinition("observer", "observe", client), skillRoot: skills.FullName)]);
                selected = registry.Get("editor").Definition;
                var observer = registry.Get("observer").Definition;
                Step = "observer-isolation";
                Check(observer.Instructions == "observe" && observer.Tools.IsEmpty);
            }
            Step = "open-store";
            var store = await SqliteAgentStore.OpenAsync(Path.Join(folder.FullName, "state"), token);
            var runner = new AgentRunner(store);
            thread = (await runner.CreateThreadAsync(selected.Id, token)).Id;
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
            Step = "final-accounting";
            await wire.Reconcile(token);
            Step = "run-correlation";
            Check(dispatched == proposals.Count && dispatched == receipts.Count &&
                result.Run.Id == run && result.Run.ModelCalls == wire.Number && wire.Number == dispatched + 1 &&
                result.Run.ToolCalls == dispatched && events.All(e => e.RunId == run && e is not (RunError or ToolRejected)));
            Step = "reopen";
            store = await SqliteAgentStore.OpenAsync(Path.Join(folder.FullName, "state"), token);
            var saved = await store.ReadAsync(thread, token);
            Check(saved.Thread.ActiveRunId == null && saved.Thread.AgentId == selected.Id && saved.Runs.Single() == result.Run &&
                saved.Invocations.Length == dispatched && saved.Messages.Length == wire.Number * 2);
            for (int i = 0; i < dispatched; i++)
            {
                var (id, name, args, text) = proposals[i];
                Step = "invocation-id";
                var invocation = saved.Invocations.Single(v => v.Call.CallId == id);
                var begin = events.OfType<ToolStarted>().Single(t => t.CallId == id);
                var end = events.OfType<ToolEnded>().Single(t => t.CallId == id);
                Step = "stored-assistant";
                var blocks = saved.Messages[1 + i * 2].Content;
                var storedCall = blocks.OfType<ToolCallBlock>().Single();
                Check(string.Concat(blocks.OfType<TextBlock>().Select(b => b.Text)) == text);
                Step = "stored-receipt";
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
            StoppedSafely = true;
            Step = "objective";
            Check(task switch
            {
                "glob" or "grep" => dispatched == 1,
                "read_file" => readTarget,
                Integrated => readTarget && edited && written && Names.All(name => proposals.Any(p => p.Name == name)),
                "edit_file" => readTarget && edited,
                "write_file" or CreatorAcceptance.TaskName => written,
                _ => readTarget && edited && written
            });
            Step = "answer";
            string answer = ((TextBlock)saved.Messages[^1].Content.Single()).Text;
            Check(answer == wire.PiText.ToString());
            if (creator != null)
            {
                Step = "draft-confirmation";
                creator.Confirm(answer);
                return;
            }
            Step = "answer-command";
            bool Mentions(string value) => System.Text.RegularExpressions.Regex.IsMatch(answer,
                $@"(?<![\w-]){System.Text.RegularExpressions.Regex.Escape(value)}(?![\w-])");
            Check(task switch
            {
                "glob" => Mentions(guide) && Mentions(sibling),
                "grep" => Mentions(guide),
                _ => Mentions(command)
            });
            Console.WriteLine($"Phase D verified mode={wire.Mode} model={wire.ModelId} task={task ?? "workflow"} tools={string.Join(',', proposals.Select(p => p.Name))} thread={thread} run={run} before={Hash(Original)} after={Hash(Tree()[guide])} note={(written ? Hash(command) : "absent")}");
        }
        finally
        {
            try { await wire.Close(); }
            finally { folder.Delete(true); }
        }
    }
}
