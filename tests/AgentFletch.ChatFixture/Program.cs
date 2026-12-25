using AgentFletch.ChatFixture;

var script = new List<Step>();
foreach (var argument in args)
{
    if (!Enum.GetNames<Reply>().Contains(argument, StringComparer.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"Expected one or more of {string.Join(", ", Enum.GetNames<Reply>())}");
        return 1;
    }

    script.Add(new Step(Enum.Parse<Reply>(argument, ignoreCase: true)));
}

await using var server = await ChatServer.StartAsync(script.Count == 0 ? [new Step(Reply.Text)] : script);
Console.WriteLine(server.Endpoint);
await server.WaitForShutdownAsync();
return 0;
