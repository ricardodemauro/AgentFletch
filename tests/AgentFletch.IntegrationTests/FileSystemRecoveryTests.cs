using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public partial class RestartTests
{
    [Fact]
    public async Task EditTemporaryProject()
    {
        if (OperatingSystem.IsLinux())
            await FileSystemConsumer.EditingTask.VerifyAsync(Token);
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
