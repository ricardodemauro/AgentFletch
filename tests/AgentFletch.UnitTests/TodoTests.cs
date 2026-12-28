using System.Text.Json;
using AgentFletch.Tools.Todo;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public class TodoTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TodoItem First = new("a", "Plan", "pending");
    private static readonly TodoItem Second = new("b", "Review", "in_progress");

    [Fact]
    public void ReplacementValidatesTheWholeListAndPreservesOrder()
    {
        TodoList current = new(2, [First, Second]);
        TodoItem[][] invalid =
        [
            [First, First], [First with { Id = "a/b" }], [First with { Title = " " }],
            [First with { Title = "two\nlines" }], [First with { Title = new string('x', 121) }],
            [First with { Status = "done" }], [First with { Status = "in_progress" }, Second],
            [.. Enumerable.Range(0, 21).Select(i => First with { Id = $"a{i}" })]
        ];
        foreach (var list in invalid)
        {
            var result = TodoTool.Decide(current, new(2, list));
            Assert.Equal("invalid", result.Outcome);
            Assert.Same(current, result.Current);
        }
        var reordered = TodoTool.Decide(current, new(2, [Second, First]));
        Assert.Equal([Second, First], reordered.Current.Items);
        Assert.Equal(3, reordered.Current.Version);
        Assert.Empty(TodoTool.Decide(reordered.Current, new(3, [])).Current.Items);
    }

    [Fact]
    public async Task MaximumUnicodePlanRemainsEditableBeyondTheHistoryWindow()
    {
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(ChecklistClient.Agent, Token);
        var agent = ChecklistClient.Profile(store, id => id == thread.Id);
        var plan = "Plan\n" + string.Join('\n', Enumerable.Repeat(new string('界', 120), 20));
        var created = await runner.RunAsync(agent, thread.Id, plan, Token);
        Assert.Equal(RunStatus.Completed, created.Run.Status);
        // More than 64 KiB of unrelated input, with no checklist tool calls.
        for (int i = 0; i < 6; i++)
            Assert.Equal(0, (await runner.RunAsync(agent, thread.Id, new string('界', 4000), Token)).Run.ToolCalls);
        var edited = await runner.RunAsync(agent, thread.Id, "Done 20", Token);
        Assert.Equal(RunStatus.Completed, edited.Run.Status);
        var current = TodoTool.Read(await store.ReadAsync(thread.Id, Token));
        Assert.Equal(2, current.Version);
        Assert.Equal(20, current.Items.Length);
        Assert.Equal("completed", current.Items[^1].Status);
    }

    private static ChatScript Propose(string id, TodoWrite write, bool extra = false)
    {
        var args = JsonSerializer.SerializeToElement(write, TodoTool.Json).Deserialize<Dictionary<string, object?>>()!;
        if (extra) args.Add("threadId", "foreign");
        return new([new(ChatRole.Assistant, [new FunctionCallContent(id, TodoTool.ToolName, args)])
            { FinishReason = ChatFinishReason.ToolCalls }]);
    }

    [Fact]
    public async Task FailedContinuationAndStaleRetryCannotUndoOrDuplicateCheckpoint()
    {
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync("owner", Token);
        TodoWrite write = new(0, [First]);
        using var client = new ScriptedChatClient(Propose("first", write), new([], Fault: new IOException()),
            Propose("retry", write), new([new(ChatRole.Assistant, "checked") { FinishReason = ChatFinishReason.Stop }]));
        var agent = new AgentDefinition("owner", "", client, [new TodoTool(store)]);
        Assert.Equal(RunStatus.Failed, (await runner.RunAsync(agent, thread.Id, "create", Token)).Run.Status);
        var committed = await store.ReadAsync(thread.Id, Token);
        Assert.Equal(1, TodoTool.Read(committed).Version);
        var receipt = Assert.Single(committed.Invocations);
        Assert.Empty(TodoTool.Read(committed with
        {
            Invocations = [receipt with { Status = InvocationStatus.Uncertain, Result = null }]
        }).Items);
        var corrupt = new ToolResultBlock("first", TodoTool.ToolName, "{}", false, JsonElement.Parse("{}"));
        Assert.Throws<InvalidDataException>(() => TodoTool.Read(committed with
        {
            Invocations = [receipt with { Result = corrupt }]
        }));
        await runner.RunAsync(agent, thread.Id, "retry", Token);
        var after = await store.ReadAsync(thread.Id, Token);
        Assert.Equal(1, TodoTool.Read(after).Version);
        var feedback = after.Invocations.Last().Result!.Details!.Value.Deserialize<TodoResult>(TodoTool.Json)!;
        Assert.Equal("conflict", feedback.Outcome);
        Assert.Equal(First, Assert.Single(feedback.Current.Items));
    }

    [Fact]
    public async Task PermissionAndNativeSchemaRejectBeforeExecution()
    {
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync("owner", Token);
        TodoWrite write = new(0, [First]);
        ChatScript reply = new([new(ChatRole.Assistant, "denied") { FinishReason = ChatFinishReason.Stop }]);
        using var client = new ScriptedChatClient(Propose("blocked", write), reply, Propose("extra", write, true), reply);
        var agent = new AgentDefinition("owner", "", client, [new TodoTool(store)], allowTool: (ctx, _) => ctx.CallId != "blocked");
        await runner.RunAsync(agent, thread.Id, "deny", Token);
        await runner.RunAsync(agent, thread.Id, "wrong shape", Token);
        var state = await store.ReadAsync(thread.Id, Token);
        Assert.Equal(2, state.Invocations.Length);
        Assert.All(state.Invocations, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
        Assert.Empty(TodoTool.Read(state).Items);
    }
}
