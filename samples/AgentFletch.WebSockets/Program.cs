using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

if (args.Length is < 1 or > 2 || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Usage: AgentFletch.WebSockets PRIVATE_DIRECTORY [SESSION_GUID] with 32 random bytes on stdin");
    return 1;
}

try
{
    var secret = new byte[32];
    await Console.OpenStandardInput().ReadExactlyAsync(secret);
    var store = await SqliteAgentStore.OpenAsync(args[0]);
    using var client = new EchoClient();
    var agent = new AgentDefinition("echo", "", client);
    var id = args.Length == 2 ? Guid.Parse(args[1]) : (await new AgentRunner(store).CreateThreadAsync(agent.Id)).Id;
    var dispatcher = new PiDispatcher(store, agent, new("local", "sample", "echo"));
    await using var host = await LoopbackHost.StartAsync(dispatcher, id, secret, CancellationToken.None);
    Console.WriteLine(host.Endpoint);
    await host.WaitForShutdownAsync();
    await dispatcher.StopSessionAsync(id).WaitAsync(TimeSpan.FromSeconds(5));
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("Local session failed. Reconcile before reuse.");
    return 1;
}
