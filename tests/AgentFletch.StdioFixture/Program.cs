using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;

using var http = Loopback.Connect(new Uri(args[0]));
using var model = args.Length > 2 && args[2] == "split" ? new SplitClient(Loopback.Adapt(http)) : Loopback.Adapt(http);
var store = await SqliteAgentStore.OpenAsync(args[1]);
var agent = new AgentDefinition("fixture", "", model, [new Lookup(args[1], args.Length > 2)]);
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
