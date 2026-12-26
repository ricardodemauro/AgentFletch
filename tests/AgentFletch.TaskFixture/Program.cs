using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using Microsoft.Extensions.AI;

// A real owner with no shared memory or clocks. The test kills it while
// parked at a pipe barrier, including while holding an executing lease.
var (directory, action) = (args[0], args[1]);
var store = await SqliteAgentStore.OpenAsync(directory);
var root = Guid.Parse(args[2]);
var delivery = Guid.Parse(args[3]);
var state = root == Guid.Empty ? null : await store.ReadTasksAsync(root);
var item = state?.Tree.Pending.FirstOrDefault(x => x.DeliveryId == delivery);
var script = action switch
{
    "publish" => Call("delegate_task", new() { ["targetId"] = "b", ["brief"] = new { objective = "inspect", relevantContext = "context", priorDecisions = "none", constraints = "local", expectedResult = "report" } }),
    "ask" => Call("ask_parent", new() { ["text"] = "Which file?" }),
    "answer" => Call("answer_child", new() { ["taskId"] = item!.TaskId.ToString(), ["questionId"] = item.QuestionId.ToString(), ["text"] = "B" }),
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
var runner = AgentRunner.CreateDelegating(store, registry, [new("a", "b")], [new("a", "b")]);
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
else if (action == "worker")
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
    await foreach (var e in runner.DeliverAsync(root, delivery))
        if (e is RunStarted && action == "claimed")
        {
            Console.WriteLine("claimed");
            await Console.In.ReadLineAsync();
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
        if (action == "dispatched")
        {
            Console.WriteLine("dispatched");
            await Console.In.ReadLineAsync();
        }
        await File.AppendAllTextAsync(Path.Combine(directory, "effects"), context.RunId + "/" + context.CallId + Environment.NewLine, CancellationToken.None);
        if (action == "execute")
        {
            Console.WriteLine("executing");
            await Console.In.ReadLineAsync();
        }
        return input;
    }
}
