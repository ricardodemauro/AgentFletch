using System.Text.Json;
using AgentFletch.FileSystemConsumer;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public partial class RestartTests
{
    [Fact]
    public async Task EditTemporaryProjectAndNarrowGrantOnReopen()
    {
        if (!OperatingSystem.IsLinux()) return;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var project = folder.CreateSubdirectory("project");
            string state = Path.Join(folder.FullName, "state");
            string outside = Path.Join(folder.FullName, "outside.txt");
            File.WriteAllText(outside, "private");
            var id = await EditingTask.VerifyAsync(project, await SqliteAgentStore.OpenAsync(state, Token), Token);
            var reopened = await SqliteAgentStore.OpenAsync(state, Token);
            var prior = await reopened.ReadAsync(id, Token);
            EditingTask.VerifyReceipts(prior);
            var read = prior.Invocations.First(i => i.Call.Name == "read_file");
            var revision = JsonElement.Parse(read.Result!.Text).GetProperty("revision").GetString();

            static ChatScript Request(string call, string name, object args) => new([new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent(call, name,
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!)])
            { FinishReason = ChatFinishReason.ToolCalls }]);
            AgentDefinition Profile(IChatClient model, bool writable) => new("editor", "", model,
                FileSystemTools.Create(new(project.FullName), [new("project", project.FullName, writable)]));

            const string root = "project";
            // The text still matches. Only the obsolete read revision should prevent this edit.
            using var writer = new ScriptedChatClient(
                Request("stale", "edit_file", new
                {
                    root,
                    path = "docs/guide.md",
                    expectedRevision = revision,
                    oldText = "build-new",
                    newText = "wrong"
                }),
                Request("duplicate", "write_file", new { root, path = "changes.txt", mode = "create", content = "wrong" }),
                Request("escape", "read_file", new { root, path = "../outside.txt" }), Done());
            var refused = await new AgentRunner(reopened).RunAsync(Profile(writer, true), id, "Check stale and unsafe requests", Token);
            Assert.Equal(RunStatus.Completed, refused.Run.Status);
            var checks = (await reopened.ReadAsync(id, Token)).Invocations.Where(i => i.RunId == refused.Run.Id);
            Assert.Collection(checks, i => Refusal(i, "stale", "conflict"), i => Refusal(i, "duplicate", "conflict"),
                i => Refusal(i, "escape", "denied"));

            // Same thread and previously successful call ID, but no write grant on this run.
            using var reader = new ScriptedChatClient(
                Request("call4", "write_file", new { root, path = "extra.txt", mode = "create", content = "wrong" }), Done());
            var current = await SqliteAgentStore.OpenAsync(state, Token);
            var denied = await new AgentRunner(current).RunAsync(Profile(reader, false), id, "Try a new note", Token);
            Assert.Equal(RunStatus.Completed, denied.Run.Status);
            Assert.Equal(["glob", "grep", "read_file"], reader.Requests[0].Options!.Tools!.Select(t => t.Name).Order());
            var final = await (await SqliteAgentStore.OpenAsync(state, Token)).ReadAsync(id, Token);
            Assert.Null(final.Thread.ActiveRunId);
            Assert.Equal(3, final.Runs.Length);
            Assert.Equal(11, final.Invocations.Length);
            var blocked = Assert.Single(final.Invocations, i => i.RunId == denied.Run.Id);
            Assert.Equal("call4", blocked.Call.CallId);
            Assert.Equal(InvocationStatus.Rejected, blocked.Status);
            Assert.Null(blocked.StartedUtc);
            Assert.True(blocked.Result!.IsError);
            Assert.Equal(blocked.Call.CallId, blocked.Result.CallId);
            EditingTask.VerifyReceipts(final);
            EditingTask.VerifyTree(project);
            Assert.Equal("private", File.ReadAllText(outside));
        }
        finally { folder.Delete(true); }

        static void Refusal(ToolInvocation invocation, string call, string reason)
        {
            Assert.Equal(InvocationStatus.Succeeded, invocation.Status);
            Assert.Equal(call, invocation.Call.CallId);
            Assert.NotNull(invocation.StartedUtc);
            Assert.Equal(call, invocation.Result!.CallId);
            Assert.False(invocation.Result.IsError);
            Assert.Equal(invocation.Call.Name, invocation.Result.Name);
            Assert.Equal(reason, JsonElement.Parse(invocation.Result.Text).GetProperty("error").GetString());
        }
    }

    private static ChatScript CreateNote() => new([new ChatResponseUpdate(ChatRole.Assistant,
        [new FunctionCallContent("create", "write_file", new Dictionary<string, object?>
        {
            ["root"] = "work", ["path"] = "note", ["mode"] = "create", ["content"] = "once"
        })]) { FinishReason = ChatFinishReason.ToolCalls }]);

    private static ChatScript Done() => new([new ChatResponseUpdate(ChatRole.Assistant,
        "done") { FinishReason = ChatFinishReason.Stop }]);

    [Fact]
    public async Task DenyWrongAgentAndMiddlewareBeforeEffect()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var tools = FileSystemTools.Create(new(dir.FullName), [new("work", dir.FullName, true)]);
            foreach (var registered in new[] { true, false })
            {
                using var model = new ScriptedChatClient(CreateNote(), Done());
                var store = new InMemoryAgentStore();
                var runner = new AgentRunner(store);
                var agent = new AgentDefinition("reader", "", model, registered ? tools : [],
                    middleware: registered ? new(tool: [(_, _, _) => default]) : null);
                var thread = await runner.CreateThreadAsync(agent.Id, Token);
                await runner.RunAsync(agent, thread.Id, "ask", Token);
                var call = Assert.Single((await store.ReadAsync(thread.Id, Token)).Invocations);
                Assert.Equal(InvocationStatus.Rejected, call.Status);
                Assert.Null(call.StartedUtc);
                Assert.Empty(dir.GetFiles());
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task PostPublicationFailureInterruptsWithoutLeakingOrRetrying()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            int published = 0;
            var tools = FileSystemTools.Bind(new(dir.FullName), [new("work", dir.FullName, true)], new(), after =>
            {
                if (!after) return;
                published++;
                throw new IOException(dir.FullName);
            });
            using var model = new ScriptedChatClient(CreateNote(), Done());
            var agent = new AgentDefinition("id", "", model, tools);
            var store = new InMemoryAgentStore();
            var runner = new AgentRunner(store);
            var thread = await runner.CreateThreadAsync(agent.Id, Token);
            var result = await runner.RunAsync(agent, thread.Id, "create", Token);
            Assert.Equal(RunStatus.Interrupted, result.Run.Status);
            Assert.Single(model.Requests);
            await Reconcile(store, agent, thread.Id);
            Assert.Equal(1, published);
            Assert.Equal("once", File.ReadAllText(Assert.Single(dir.GetFiles()).FullName));
        }
        finally { dir.Delete(true); }
    }

    private static async Task Reconcile(IAgentStore store, AgentDefinition agent, Guid id)
    {
        var snapshot = await store.ReadAsync(id, Token);
        var invocation = Assert.Single(snapshot.Invocations);
        Assert.Equal(InvocationStatus.Uncertain, invocation.Status);
        Assert.True(invocation.Result!.IsError);
        Assert.Equal(store is SqliteAgentStore ? "Interrupted. External outcome unknown. Do not retry." :
            "Tool outcome uncertain. Do not retry.", invocation.Result.Text);
        var page = await agent.ToolRegistry["read_file"].InvokeAsync(
            """{"root":"work","path":"note"}""", new(id, invocation.RunId, "check"), Token);
        Assert.Equal("once", page.GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("once"u8)),
            page.GetProperty("revision").GetString());
        var next = await new AgentRunner(store).RunAsync(agent, id, "confirmed", Token);
        Assert.Equal(RunStatus.Completed, next.Run.Status);
        Assert.Single((await store.ReadAsync(id, Token)).Invocations);
    }

    [Fact(Timeout = 90000)]
    public async Task LostFileReceiptIsReconciledAfterOwnerExit()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_CHILD") is { } child)
        {
            var args = child.Split('|', 3);
            var store = await SqliteAgentStore.OpenAsync(args[2], Token);
            string root = Path.Join(args[2], "work");
            using var client = new ScriptedChatClient(CreateNote());
            var agent = new AgentDefinition("id", "", client, FileSystemTools.Create(new(root), [new("work", root, true)]));
            var runner = new AgentRunner(new StopAtCheckpoint(store, args[2], args[0]));
            await runner.RunAsync(agent, Guid.Parse(args[1]), "create", Token);
            Assert.Fail("Expected process interruption.");
            return;
        }

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var project = folder.CreateSubdirectory("work").FullName;
            var database = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
            var thread = await database.CreateThreadAsync("id", Token);
            using var process = StartChild(folder.FullName, "filesystem", thread.Id, nameof(LostFileReceiptIsReconciledAfterOwnerExit));
            var output = process.StandardOutput.ReadToEndAsync(Token);
            try
            {
                while (!File.Exists(Path.Join(folder.FullName, "ready")))
                {
                    if (process.HasExited)
                        Assert.Fail(await output);
                    await Task.Delay(25, TestContext.Current.CancellationToken);
                }
                Assert.Equal("once", File.ReadAllText(Path.Join(project, "note")));
            }
            finally
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
            var reopened = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
            var current = await reopened.ReadAsync(thread.Id, Token);
            Assert.Equal(InvocationStatus.Executing, Assert.Single(current.Invocations).Status);
            await reopened.RecoverInterruptedRunAsync(thread.Id, Assert.Single(current.Runs).Id, current.Thread.Revision, Token);
            using var model = new ScriptedChatClient(Done());
            await Reconcile(reopened, new("id", "", model, FileSystemTools.Create(new(project),
                [new("work", project, true)])), thread.Id);
        }
        finally { folder.Delete(true); }
    }
}
