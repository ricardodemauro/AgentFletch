using AgentFletch;
using AgentFletch.Storage.Sqlite;

var directory = args.Single();
var store = await SqliteAgentStore.OpenAsync(directory);
using var model = new EchoClient();
var agent = new AgentDefinition("demo", "", model);
var runner = new AgentRunner(store);
var thread = await runner.CreateThreadAsync(agent.Id);
var result = await runner.RunAsync(agent, thread.Id, "Remember this");
var reopened = await SqliteAgentStore.OpenAsync(directory);
var snapshot = await reopened.ReadAsync(thread.Id, CancellationToken.None);
if (snapshot.Runs.Single() != result.Run || result.Run.Status != RunStatus.Completed ||
    snapshot.Thread.ActiveRunId != null || snapshot.Messages.Length != 2 ||
    snapshot.Messages[^1].Content.Single() is not TextBlock { Text: "Remember this" })
    throw new InvalidOperationException("Unexpected persisted turn.");
Console.WriteLine("SQLite reopened with one complete turn.");

// The optional local Checklist profile uses the same packaged runner and store.
var checklist = await runner.CreateThreadAsync(ChecklistClient.Agent);
foreach (var (prompt, version, first) in new[] {
    ("Plan\nCheck slides\nSend notes", 1, "pending"),
    ("Start 1", 2, "in_progress"), ("Done 1", 3, "completed"),
    ("Done 1", 3, "completed"), ("Done 2", 4, "completed") })
{
    var db = await SqliteAgentStore.OpenAsync(directory);
    var profile = ChecklistClient.Profile(db, id => id == checklist.Id);
    var turn = await new AgentRunner(db).RunAsync(profile, checklist.Id, prompt);
    var saved = await (await SqliteAgentStore.OpenAsync(directory)).ReadAsync(checklist.Id, CancellationToken.None);
    var list = AgentFletch.Tools.Todo.TodoTool.Read(saved);
    if (turn.Run is not { Status: RunStatus.Completed, ModelCalls: 2, ToolCalls: 1 } ||
        list.Version != version || list.Items is not [var a, var b] || a.Status != first ||
        b.Status != (version == 4 ? "completed" : "pending") || a.Id != "v1-1" || b.Id != "v1-2")
        throw new InvalidOperationException("Unexpected checklist checkpoint.");
    Console.WriteLine($"Checklist v{version} · {a.Status}, {b.Status}");
}
