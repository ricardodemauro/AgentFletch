using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;

using var http = Loopback.Connect(new Uri(args[0]));
var mode = args.ElementAtOrDefault(2);
using var model = mode == "split" ? new SplitClient(Loopback.Adapt(http)) : Loopback.Adapt(http);
var store = await SqliteAgentStore.OpenAsync(args[1]);
if (mode is not (null or "split" or "block" or "cap"))
{
    var host = BoundaryFixture.Create(store, model, args[1], mode);
    var session = await store.CreateThreadAsync("fixture", CancellationToken.None);
    return await StdioHost.RunAsync(host, session.Id);
}
var agent = new AgentDefinition("fixture", "", model, [new Lookup(args[1], mode == "block")],
    limits: mode == "cap" ? new(maxModelCalls: 1) : null);
var thread = await new AgentRunner(store).CreateThreadAsync(agent.Id);
return await StdioHost.RunAsync(new PiDispatcher(store, agent,
    new("openai-completions", "fixture", ChatServer.Model)), thread.Id);

file sealed record Query(string City);

file sealed class Lookup(string directory, bool block) : ITool<Query, string>
{
    public string Name => "lookup";
    public string Description => "Look up a country.";
    public async ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
    {
        await File.AppendAllTextAsync(Path.Combine(directory, "effects"), input.City, CancellationToken.None);
        if (block)
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        return "Peru";
    }
}
