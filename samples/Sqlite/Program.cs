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
