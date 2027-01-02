using System.Reflection;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using Microsoft.Extensions.AI;

if (args is ["--synthetic-deliveries"])
{
    // Never accept a source directory, agent definition or provider from the caller.
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var token = deadline.Token;
    var scratch = Directory.CreateTempSubdirectory("af-synthetic-");
    var sourceStore = await SqliteAgentStore.OpenAsync(scratch.FullName, token);
    List<TaskState> expected = [];
    foreach (var detached in new[] { false, true })
    {
        Dictionary<string, object?> answer = [];
        using var parentModel = new ScriptedChatClient(Say("frozen"), Call(detached ? "detach_task" : "delegate_task", new()
        {
            ["targetId"] = "child",
            ["historyExchanges"] = detached ? 0 : 1,
            ["brief"] = new { objective = "inspect", relevantContext = "fixture", priorDecisions = "none", constraints = "local", expectedResult = "report" }
        }), detached ? Say("summary") : Call("answer_child", answer), Say("summary"));
        using var childModel = new ScriptedChatClient(detached ? Say("background") :
            Call("ask_parent", new() { ["text"] = "Which environment?" }), Say("test 🌐"));
        var parent = new AgentDefinition("parent", "", parentModel);
        var agents = new AgentRegistry([new(parent, ["child"]), new(new AgentDefinition("child", "", childModel))]);
        var engine = AgentRunner.CreateDelegating(sourceStore, agents, [new("parent", "child", 1)], [new("parent", "child")]);
        var id = (await engine.CreateThreadAsync("parent", token)).Id;
        await engine.RunAsync(parent, id, "Prior", token);
        if (detached)
        {
            await using var worker = new DelegationWorker(engine, 1);
            await worker.StartAsync(token);
            await engine.RunAsync(parent, id, "Inspect", token);
            while (true)
            {
                var tree = await engine.ReadLinkedAsync(id, token);
                if (tree.Receipts.Length == 2 && tree.Receipts.All(x => x.Status == RunStatus.Completed)) break;
                await Task.Delay(25, token);
            }
            await worker.StopAsync(token);
        }
        else
        {
            await engine.RunAsync(parent, id, "Inspect", token);
            foreach (var kind in new[] { DeliveryKind.Start, DeliveryKind.Question, DeliveryKind.Answer, DeliveryKind.Result })
            {
                var next = (await engine.ReadLinkedAsync(id, token)).Eligible.Single(x => x.Kind == kind);
                if (kind == DeliveryKind.Question)
                {
                    answer["taskId"] = next.TaskId.ToString();
                    answer["questionId"] = next.QuestionId.ToString();
                    answer["text"] = "test";
                }
                await foreach (var _ in engine.DeliverAsync(id, next.DeliveryId, token)) { }
            }
        }
        expected.Add(await sourceStore.ReadTasksAsync(id, token));
    }
    using var db = sourceStore.OpenContext();
    var sample = new AgentFletch.TaskFixture.ProjectionVector([.. expected], [.. db.Threads], [.. db.Runs],
        [.. db.Messages], [.. db.ToolInvocations], [.. db.TaskRoots], [.. db.TaskMembers], [.. db.TaskRuns],
        [.. db.TaskCommits], [.. db.Tasks], [.. db.FrozenPairs], [.. db.Questions], [.. db.Deliveries],
        [.. db.Receipts], [.. db.Answers]);
    await System.Text.Json.JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), sample, cancellationToken: token);
    return;
}

// A real owner with no shared memory or clocks. The test kills it while
// parked at a pipe barrier, including while holding an executing lease.
var (directory, action) = (args[0], args[1]);
var store = await SqliteAgentStore.OpenAsync(directory);
if (action is "web-reserved" or "web-ready" or "web-queued" or "web-review-effect" or "web-linked-effect")
{
    // The browser test kills this owner after publication or inside a real local effect.
    var review = action is "web-reserved" or "web-review-effect";
    var effect = action.EndsWith("-effect", StringComparison.Ordinal);
    var source = review ? "Lead" : "Planner";
    var target = review ? "Reviewer" : "Supplies";
    var queued = action == "web-queued";
    var input = review ? "Book hall @Jo" : queued ? "Workshop for 12 people. Stay available." : "Workshop for 12 people. Wait for Supplies.";
    Dictionary<string, object?> arguments = new()
    {
        ["targetId"] = target,
        ["brief"] = new { objective = "check", relevantContext = review ? input : "12", priorDecisions = "none", constraints = "local", expectedResult = "report" }
    };
    if (queued)
        arguments["continue_parent"] = true;
    using var sourceModel = new ScriptedChatClient(effect ? Call("probe", new() { ["input"] = "value" }) :
        Call(review ? "transfer_to_agent" : "delegate_task", arguments),
        Say("Ready"), Say("Saved a note for Planner (4 characters)."), Call("ask_parent", new() { ["text"] = "How many spare packs?" }));
    var sender = new AgentDefinition(source, "", sourceModel, effect ? [new Probe(directory, "execute")] : [],
        limits: new(maxModelCalls: 1, maxToolCalls: 1, maxQueuedInputs: 1, maxQueuedRuns: 1));
    var receivers = new AgentRegistry([new(sender, [target]), new(new AgentDefinition(target, "", sourceModel))]);
    var engine = review ? new AgentRunner(store, receivers, [new(source, target, 0, 0)], maxSwitchesPerEpisode: 2)
        : AgentRunner.CreateLinked(store, receivers, [new(source, target)], new(1, 1, 1, 1));
    var id = (await engine.CreateThreadAsync(source)).Id;
    await File.WriteAllTextAsync(Path.Combine(directory, $"{id:D}.thread"), review ? "handoff:Lead" : "linked:Planner");
    Console.WriteLine(id);
    if (queued)
    {
        async Task Deliver(DeliveryKind kind)
        {
            var notice = (await engine.ReadLinkedAsync(id)).Eligible.Single(d => d.Kind == kind);
            await foreach (var _ in engine.DeliverAsync(id, notice.DeliveryId)) { }
        }
        await engine.RunAsync(sender, id, input);
        await Deliver(DeliveryKind.ContinueParent);
        await foreach (var step in engine.StreamAsync(sender, id, "Planner note: Hall"))
        {
            if (step is RunStarted)
                await engine.EnqueueAsync(sender, id, QueuedInputKind.FollowUp, "Queued note: Discard");
            if (step is RunEnded)
            {
                await Deliver(DeliveryKind.Start);
                Console.WriteLine("queued");
                await Console.In.ReadLineAsync();
            }
        }
        return;
    }
    await foreach (var entry in engine.StreamAsync(sender, id, input))
        if (entry is RunEnded)
        {
            Console.WriteLine("reserved");
            await Console.In.ReadLineAsync();
        }
    return;
}
if (action == "web-hold")
{
    // Seed the disposable web test store before the published host opens it.
    // A real child effect has an unknown outcome. No test tool is in the host.
    using var ownerModel = new ScriptedChatClient(Call("detach_task", new()
    {
        ["targetId"] = "Supplies",
        ["brief"] = new { objective = "count", relevantContext = "12", priorDecisions = "none", constraints = "local", expectedResult = "count" }
    }));
    using var supplyModel = new ScriptedChatClient(Call("probe", new() { ["input"] = "value" }));
    var organizer = new AgentDefinition("Organizer", "", ownerModel);
    var supplies = new AgentDefinition("Supplies", "", supplyModel, [new Probe(directory, action)]);
    var agents = new AgentRegistry([new(organizer, ["Supplies"]), new(supplies)]);
    var host = AgentRunner.CreateDelegating(store, agents, [], [new("Organizer", "Supplies")], new(1, 1, 1, 1));
    var workshop = (await host.CreateThreadAsync("Organizer")).Id;
    var worker = new DelegationWorker(host, 1);
    await worker.StartAsync();
    await host.RunAsync(organizer, workshop, "Workshop for 12 people. Check supplies in the background.");
    var stopped = await worker.Completion.WaitAsync(TimeSpan.FromSeconds(20));
    if (stopped.UnresolvedRunIds.Length != 1 || (await host.InspectTaskEffectHoldsAsync(workshop)).Length != 1)
        throw new InvalidOperationException("Expected a single unresolved effect.");
    try { await worker.DisposeAsync(); }
    catch (InvalidOperationException) when (worker.State == WorkerState.Disposed) { }
    await File.WriteAllTextAsync(Path.Combine(directory, $"{workshop:D}.thread"), "detached:Organizer");
    Console.WriteLine(workshop);
    return;
}
if (action.StartsWith("loss-", StringComparison.Ordinal))
{
    store = new SqliteAgentStore(store, new AgentFletch.TaskFixture.LostResponse
    {
        Target = action.Split('-')[1],
        FailRead = action.EndsWith("-unknown", StringComparison.Ordinal),
        Advance = async () => { Console.WriteLine("proof"); await Console.In.ReadLineAsync(); }
    });
}
var root = Guid.Parse(args[2]);
var delivery = Guid.Parse(args[3]);
var state = root == Guid.Empty ? null : await store.ReadTasksAsync(root);
var item = state?.Tree.Pending.FirstOrDefault(x => x.DeliveryId == delivery);
var script = action switch
{
    "publish" => Call("delegate_task", new() { ["targetId"] = "b", ["brief"] = new { objective = "inspect", relevantContext = "context", priorDecisions = "none", constraints = "local", expectedResult = "report" } }),
    "ask" or "control" => Call("ask_parent", new() { ["text"] = "Which file?" }),
    "answer" => Call("answer_child", new() { ["taskId"] = item!.TaskId.ToString(), ["questionId"] = item.QuestionId.ToString(), ["text"] = "B" }),
    var loss when loss.StartsWith("loss-", StringComparison.Ordinal) => Call("probe", new() { ["input"] = "value" }),
    "execute" or "paired" or "pending" or "dispatched" => Call("probe", new() { ["input"] = "value" }),
    _ => Say("done")
};
var gate = new ChatBarrier();
using var model = new ScriptedChatClient(script, Say("after effect") with { Barrier = action == "paired" ? gate : null });
var lead = new AgentDefinition("a", "", model);
var child = new AgentDefinition("b", "", model, [new Probe(directory, action)], allowTool: (_, _) =>
{
    if (action == "pending")
    {
        Console.WriteLine("pending");
        Console.ReadLine();
    }
    return true;
});
var registry = new AgentRegistry([new(lead, ["b"]), new(child)]);
var port = DispatchProxy.Create<IPersistentTaskStore, OwnerBarrier>();
((OwnerBarrier)port).Configure(store, action);
var runner = AgentRunner.CreateDelegating(port, registry, [new("a", "b")], [new("a", "b")]);
if (root == Guid.Empty)
    root = (await runner.CreateThreadAsync("a")).Id;
else
    await runner.AttachTaskRootAsync(root);
Console.WriteLine(root);
await Console.In.ReadLineAsync();
if (action == "publish")
    await runner.RunAsync(lead, root, "go");
else if (action == "parent")
{
    await foreach (var itemEvent in runner.StreamAsync(lead, root, "other turn"))
        if (itemEvent is RunStarted)
        {
            Console.WriteLine("parent");
            await Console.In.ReadLineAsync();
        }
}
else if (action == "cancel")
    Console.WriteLine(await runner.CancelLinkedAsync(root, delivery));
else if (action is "worker" or "park")
{
    await using var worker = new DelegationWorker(runner, 1);
    await worker.StartAsync();
    Console.WriteLine("started");
    await Console.In.ReadLineAsync();
    await worker.StopAsync();
}
else
{
    if (action == "paired")
        _ = Task.Run(async () => { await gate.Entered; Console.WriteLine("paired"); });
    try
    {
        await foreach (var e in runner.DeliverAsync(root, delivery))
            if (e is RunStarted && action == "claimed")
            {
                Console.WriteLine("claimed");
                await Console.In.ReadLineAsync();
            }
    }
    catch (IOException error) when (action == "authorization" && error.Data["OperationId"] is Guid)
    {
        Console.WriteLine("confirmed");
    }
    catch (SqliteTaskWriteException error)
    {
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(error.Write));
        Console.WriteLine(error.Committed?.ToString() ?? "unknown");
    }
}
Console.WriteLine($"done {model.Requests.Length}");
await Console.In.ReadLineAsync();

static ChatScript Say(string text) => new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }]);
static ChatScript Call(string name, Dictionary<string, object?> input) => new([new ChatResponseUpdate(ChatRole.Assistant,
    [new FunctionCallContent("call",name,input)]){FinishReason=ChatFinishReason.ToolCalls}]);

internal sealed class Probe(string directory, string action) : ITool<string, string>
{
    public string Name => "probe";
    public string Description => "test";
    public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
    {
        await File.AppendAllTextAsync(Path.Combine(directory, "effects"), context.RunId + "/" + context.CallId + Environment.NewLine, CancellationToken.None);
        if (action == "web-hold")
            throw new IOException("Unconfirmed local effect.");
        if (action == "execute")
        {
            Console.WriteLine("executing");
            await Console.In.ReadLineAsync();
        }
        return input;
    }
}

// Suspend between storage and execution. No tool or model code has been
// entered for dispatched or authorization, respectively.
public class OwnerBarrier : DispatchProxy
{
    private IPersistentTaskStore _store = null!;
    private string _action = "";
    private int _scans;

    internal void Configure(IPersistentTaskStore store, string action) => (_store, _action) = (store, action);

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (_action == "authorization" && method!.Name == nameof(IPersistentTaskStore.ProveAsync))
            return ConfirmAsync((TaskChange)args![0]!);
        var result = method!.Invoke(_store, args);
        if (_action == "park" && method.Name == nameof(IPersistentTaskStore.SequenceAsync) &&
            Interlocked.Increment(ref _scans) == 2)
            return ParkAsync((ValueTask<long>)result!);
        if (_action == "dispatched" && method.Name == nameof(IAgentStore.BeginToolAsync) ||
            _action == "control" && method.Name == nameof(IAgentStore.CommitAsync) &&
            args![2] is System.Collections.Immutable.ImmutableArray<AgentMessage> messages && messages.Single().Role == MessageRole.Tool)
            return CheckpointAsync((ValueTask<AgentThread>)result!);
        if (_action == "authorization" && args is [TaskChange { Authorization: not null }, CancellationToken])
            return LoseAsync((ValueTask<bool>)result!);
        return result;
    }

    private static async ValueTask<long> ParkAsync(ValueTask<long> read)
    {
        var sequence = await read;
        // A second negative scan follows an actual idle worker wait.
        Console.WriteLine("parked");
        return sequence;
    }

    private async ValueTask<AgentThread> CheckpointAsync(ValueTask<AgentThread> commit)
    {
        var thread = await commit;
        Console.WriteLine(_action);
        await Console.In.ReadLineAsync();
        return thread;
    }

    private static async ValueTask<bool> LoseAsync(ValueTask<bool> commit) =>
        await commit ? throw new IOException("Authorization acknowledgement lost.") : false;

    private async ValueTask<bool> ConfirmAsync(TaskChange change)
    {
        Console.WriteLine("authorization");
        await Console.In.ReadLineAsync();
        return await _store.ProveAsync(change) ? true : throw new InvalidOperationException();
    }
}
