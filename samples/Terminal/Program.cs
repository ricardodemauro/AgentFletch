using System.Diagnostics;
using System.Reflection;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

try
{
    // The launcher prepares a private disposable directory per build.
    var directory = Path.Combine(AppContext.BaseDirectory, "state");
    var store = await SqliteAgentStore.OpenAsync(directory);
    if (args is ["--host", var endpoint, var thread])
    {
        using var connection = Loopback.Connect(new Uri(endpoint));
        using var adapter = Loopback.Adapt(connection);
        return await StdioHost.RunAsync(Scenario.Host(store, adapter, directory), Guid.Parse(thread));
    }

    var socketMode = args.Contains("--ws");
    var trace = args.Contains("--trace");
    var selection = args.Where(a => a is not ("--ws" or "--trace")).ToArray();
    var id = selection switch
    {
        [] => (await new AgentRunner(store).CreateThreadAsync("terminal")).Id,
        ["--open", var value] => Guid.Parse(value),
        _ => throw new ArgumentException()
    };
    var snapshot = await store.ReadAsync(id, default);
    if (snapshot.Thread.AgentId != "terminal" || snapshot.Thread.ActiveRunId != null)
        throw new InvalidOperationException();

    var scenario = new Scenario();
    await using var server = await ChatServer.StartAsync([], route: scenario.Route);
    var terminal = new Terminal(store, snapshot, scenario, server, trace);
    var version = typeof(AgentRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    Console.WriteLine($"AgentFletch {version}");
    Console.WriteLine($"{(socketMode ? "WebSocket" : "stdio")}   |   local HTTP mock + SQLite");
    Console.WriteLine($"Thread {id}");
    Console.WriteLine("Try lookup Lima, recall, write, deny or slow. Synthetic input only.");
    Console.WriteLine("/steer TEXT   /follow TEXT   /release   /clear   /abort   /state   /history   /quit");

    if (socketMode)
    {
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var host = await LoopbackHost.StartAsync(Scenario.Host(store, model, directory), id, secret, default);
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Convert.ToBase64String(secret));
        await socket.ConnectAsync(host.Endpoint, default);
        var buffer = new byte[8 * 1024 * 1024 + 1];
        async Task<string> Receive()
        {
            int size = 0;
            while (size < buffer.Length)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(size), default);
                if (frame.MessageType != WebSocketMessageType.Text)
                    throw new EndOfStreamException();
                size += frame.Count;
                if (frame.EndOfMessage)
                    return Encoding.UTF8.GetString(buffer, 0, size);
            }
            throw new InvalidDataException();
        }
        await terminal.RunAsync(Receive, line => socket.SendAsync(Encoding.UTF8.GetBytes(line).AsMemory(),
            WebSocketMessageType.Text, true, default).AsTask());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
        return 0;
    }

    using var child = Process.Start(new ProcessStartInfo("dotnet")
    {
        ArgumentList = { typeof(Terminal).Assembly.Location, "--host", server.Endpoint.AbsoluteUri, id.ToString() },
        RedirectStandardInput = true,
        RedirectStandardOutput = true
    })!;
    try
    {
        await terminal.RunAsync(async () => await child.StandardOutput.ReadLineAsync() ?? throw new EndOfStreamException(),
            child.StandardInput.WriteLineAsync);
        child.StandardInput.Close();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        return child.ExitCode;
    }
    finally
    {
        if (!child.HasExited)
            child.Kill();
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"Terminal stopped ({error.GetType().Name}). Check thread and durable state before reuse.");
    return 1;
}
