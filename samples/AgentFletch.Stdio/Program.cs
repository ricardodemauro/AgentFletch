using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Usage: AgentFletch.Stdio PRIVATE_DIRECTORY [SESSION_GUID]");
    return 1;
}

try
{
    var store = await SqliteAgentStore.OpenAsync(args[0]);
    using var client = new EchoClient();
    var agent = new AgentDefinition("echo", "", client);
    var id = args.Length == 2 ? Guid.Parse(args[1]) : (await new AgentRunner(store).CreateThreadAsync(agent.Id)).Id;
    return await StdioHost.RunAsync(new PiDispatcher(store, agent, new("local", "sample", "echo")), id);
}
catch (Exception)
{
    Console.Error.WriteLine("Unable to open stdio session.");
    return 1;
}
