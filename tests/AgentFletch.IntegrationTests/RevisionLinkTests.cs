using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class RevisionLinkTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly RevisionLink _link = new("Outline", Guid.NewGuid());
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly CancellationTokenSource _owner = new();
    private readonly CancellationTokenSource _target = new();
    public void Dispose()
    {
        _owner.Dispose();
        _target.Dispose();
        _folder.Delete(true);
    }

    private async Task<(SqliteAgentStore Store, AgentRevision Row)> Setup()
    {
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        File.WriteAllText(Path.Join(_folder.CreateSubdirectory("delegation-v1").FullName, "SKILL.md"), "Local assignment.");
        var row = await store.CreateAgentAsync("Lead", "private parent instructions", _link.ProfileId, Token);
        return (store, row);
    }

    private static ChatScript Call(string id, string name, object args, ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(id, name,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!)])
        { FinishReason = ChatFinishReason.ToolCalls }], barrier);

    private static ChatScript Load() => Call("load", "load_skill", new { skill_id = "delegation-v1" });
    private static ChatScript Assign(string targetId = "Outline", int historyExchanges = 0, bool proceed = false, ChatBarrier? gate = null) =>
        Call("assign", "call_tool", new
        {
            name = "delegate_task",
            arguments = new
            {
                targetId,
                historyExchanges,
                continue_parent = proceed,
                brief = new { objective = "Format notes", relevantContext = "facts", priorDecisions = "none", constraints = "short", expectedResult = "outline" }
            }
        }, gate);
    private static ChatScript Say(string text) => new([new ChatResponseUpdate(ChatRole.Assistant, text)
    { FinishReason = ChatFinishReason.Stop }]);

    private static async Task Deliver(AgentRunner runner, Guid root, TaskDelivery item)
    {
        await foreach (var e in runner.DeliverAsync(root, item.DeliveryId, Token))
            if (e is RunEnded ended) Assert.Equal(RunStatus.Completed, ended.Result.Run.Status);
    }

    [Fact]
    public async Task ApprovedEdgeUsesOneProxyReceiptAndIsOnlyHistoryAfterRestart()
    {
        var (store, row) = await Setup();
        using var parent = new ScriptedChatClient(Load(), Assign(), Say("reported"));
        using var child = new ScriptedChatClient(Say("one item"));
        var (runner, agent) = await _link.ResolveAsync(store, row.Binding, parent, child, _folder.FullName,
            r => r.Binding == row.Binding ? _owner.Token : default, _target.Token, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.CreateThreadAsync("Outline", Token).AsTask());
        var root = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
        Assert.Throws<ArgumentException>(() => new AgentRegistry([new(agent, ["Outline"]), new(new AgentDefinition("Outline", "", child))]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentRunner(store).RunAsync(agent, root, "wrong mode", Token));
        var run = await runner.RunAsync(agent, root, "private user text", Token);
        var state = await runner.ReadLinkedAsync(root, Token);
        var task = Assert.Single(state.Tasks);
        Assert.Equal(run.Run.Id, task.Link.ParentRunId);
        Assert.Equal(root, task.Link.ParentThreadId);
        Assert.Equal("assign", task.Link.CallId);
        Assert.Equal("Outline", task.Link.TargetId);
        Assert.Empty(task.SharedUserOrdinals);
        var start = Assert.Single(state.Eligible);
        await Deliver(runner, root, start);
        var request = Assert.Single(child.Requests);
        Assert.Empty(request.Options?.Tools ?? []);
        Assert.DoesNotContain("private", string.Join(" ", request.Messages.Select(m => m.Text)));
        Assert.Contains("Format notes", string.Join(" ", request.Messages.Select(m => m.Text)));
        var result = Assert.Single((await runner.ReadLinkedAsync(root, Token)).Eligible);
        Assert.Equal("one item", result.Outcome!.Text);
        await Deliver(runner, root, result);
        var reopened = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var history = (await reopened.ReadTasksAsync(root, Token)).Tree;
        Assert.Empty(history.Pending);
        Assert.Equal([start, result], history.Receipts.Select(r => r.Delivery));
        Assert.All(history.Receipts, r => Assert.Equal(task.Link.TaskId, r.Delivery.TaskId));
        Assert.Equal(task.Link.ChildThreadId, start.ToThreadId);
        Assert.NotEqual(root, start.ToThreadId);
        Assert.Equal(root, result.ToThreadId);
        var saved = await reopened.ReadAsync(root, Token);
        var receipt = Assert.Single(saved.Invocations, i => i.Call.CallId == "assign");
        Assert.Equal("delegate_task", receipt.Call.Name);
        Assert.Equal(run.Run.Id, receipt.RunId);
        Assert.Equal(InvocationStatus.Succeeded, receipt.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _link.ResolveAsync(reopened, row.Binding,
            parent, child, _folder.FullName, _ => default, _target.Token, Token).AsTask());
        var (fresh, _) = await _link.ResolveAsync(reopened, row.Binding, parent, child, _folder.FullName,
            _ => _owner.Token, _target.Token, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.AttachTaskRootAsync(root, Token).AsTask());
        Assert.Single(child.Requests);
        Assert.Equal(3, parent.Requests.Length);
    }

    [Theory]
    [InlineData("Other", 0, true, false)]
    [InlineData("Outline", 1, true, false)]
    [InlineData("Outline", 0, false, false)]
    [InlineData("Outline", 0, true, true)]
    public async Task NoCrossTargetHistoryOrUndisclosedAssignment(string target, int history, bool load, bool proceed)
    {
        var (store, row) = await Setup();
        using var parent = new ScriptedChatClient([.. load ? new[] { Load() } : [], Assign(target, history, proceed), Say("declined")]);
        using var child = new ScriptedChatClient();
        var (runner, agent) = await _link.ResolveAsync(store, row.Binding, parent, child, _folder.FullName, _ => _owner.Token, _target.Token, Token);
        var root = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
        await runner.RunAsync(agent, root, "no", Token);
        Assert.Empty((await store.ReadTasksAsync(root, Token)).Tree.Tasks);
        var rejected = Assert.Single((await store.ReadAsync(root, Token)).Invocations, i => i.Call.CallId == "assign");
        Assert.Equal(InvocationStatus.Rejected, rejected.Status);
        Assert.Null(rejected.StartedUtc);
        Assert.Empty(child.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementAndIndependentTargetRevocationBlockDeliveryBeforeClaim(bool archive)
    {
        var (store, row) = await Setup();
        using var parent = new ScriptedChatClient(Load(), Assign());
        using var child = new ScriptedChatClient();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RevisionLink("Outline", Guid.NewGuid())
            .ResolveAsync(store, row.Binding, parent, child, _folder.FullName, _ => _owner.Token, _target.Token, Token).AsTask());
        var (runner, agent) = await _link.ResolveAsync(store, row.Binding, parent, child, _folder.FullName, _ => _owner.Token, _target.Token, Token);
        var root = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
        await runner.RunAsync(agent, root, "go", Token);
        var start = Assert.Single((await runner.ReadLinkedAsync(root, Token)).Eligible);
        if (archive) await store.ArchiveAgentAsync(row.Id, row.Binding, Token);
        else _target.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Deliver(runner, root, start));
        Assert.Empty((await store.ReadTasksAsync(root, Token)).Tree.Receipts);
        Assert.Empty(child.Requests);
    }

    [Fact]
    public async Task RevocationLeavesSteeringPendingWhileAlreadySentReplySettles()
    {
        var (store, row) = await Setup();
        var gate = new ChatBarrier();
        using var parent = new ScriptedChatClient(Say("already sent") with { Barrier = gate });
        using var child = new ScriptedChatClient();
        var (runner, agent) = await _link.ResolveAsync(store, row.Binding, parent, child, _folder.FullName,
            _ => _owner.Token, _target.Token, Token);
        var root = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
        var running = runner.RunAsync(agent, root, "go", Token);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var pending = await runner.EnqueueAsync(agent, root, QueuedInputKind.Steering, "later", cancellationToken: Token);
        _target.Cancel();
        gate.Release();
        var result = await running;
        Assert.Equal(pending, Assert.Single((await store.ReadAsync(root, Token)).PendingInputs));
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Single(parent.Requests);
        Assert.Empty(child.Requests);
    }

    [Fact]
    public async Task RevocationWhileModelIsRunningStopsAssignment()
    {
        var (store, row) = await Setup();
        var gate = new ChatBarrier();
        using var parent = new ScriptedChatClient(Load(), Assign(gate: gate));
        using var child = new ScriptedChatClient();
        var (runner, agent) = await _link.ResolveAsync(store, row.Binding, parent, child, _folder.FullName,
            _ => _owner.Token, _target.Token, Token);
        var root = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
        var running = runner.RunAsync(agent, root, "go", Token);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        _owner.Cancel();
        gate.Release();
        await running;
        Assert.Empty((await store.ReadTasksAsync(root, Token)).Tree.Tasks);
        Assert.Empty(child.Requests);
    }
}
