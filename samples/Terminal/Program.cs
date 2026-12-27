using System.Diagnostics;
using System.Reflection;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using Microsoft.Extensions.AI;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

try
{
    // The launcher prepares a private disposable directory per build.
    var directory = Path.Combine(AppContext.BaseDirectory, "state");
    var store = await SqliteAgentStore.OpenAsync(directory);
    // The acceptance driver supplies only a short-lived loopback capability.
    var acceptance = args.FirstOrDefault() == "--phase-b";
    if (acceptance)
    {
        if (Environment.GetEnvironmentVariable("OLLAMA_API_KEY") != null || Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") != null)
            throw new InvalidOperationException();
        args = args[1..];
    }
    var relay = acceptance ? new Uri(Environment.GetEnvironmentVariable("PHASE_B_ENDPOINT")!) : null;
    IChatClient Adapt(HttpClient http)
    {
        if (!acceptance) return Loopback.Adapt(http);
        http.DefaultRequestHeaders.Add("X-Phase-B", Environment.GetEnvironmentVariable("PHASE_B_LOCAL") ?? throw new InvalidDataException());
        http.Timeout = TimeSpan.FromSeconds(85);
        return Loopback.Adapt(http, "gpt-oss:120b");
    }
    PiDispatcher Host(IChatClient model) => acceptance
        ? new(store, new("terminal", "", model, limits: new(1, 0, TimeSpan.FromSeconds(90), maxInputChars: 512)),
            new("openai-completions", "ollama", "gpt-oss:120b"))
        : Scenario.Host(store, model, directory);

    if (args is ["--host", var endpoint, var thread])
    {
        using var connection = Loopback.Connect(relay ?? new Uri(endpoint));
        using var adapter = Adapt(connection);
        return await StdioHost.RunAsync(Host(adapter), Guid.Parse(thread));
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
    await using var server = acceptance ? null : await ChatServer.StartAsync([], route: scenario.Route);
    var backend = relay ?? server!.Endpoint;
    var terminal = new Terminal(store, snapshot, scenario, server, trace);
    var version = typeof(AgentRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    Console.WriteLine($"AgentFletch {version}");
    Console.WriteLine($"{(socketMode ? "WebSocket" : "stdio")}   |   {(acceptance ? "Phase B" : "local HTTP mock")} + SQLite");
    Console.WriteLine($"Thread {id}");
    if (!acceptance) Console.WriteLine("Try lookup Lima, recall, write, deny or slow. Synthetic input only.");
    Console.WriteLine("/steer TEXT   /follow TEXT   /release   /clear   /abort   /state   /history   /quit");

    if (socketMode)
    {
        using var http = Loopback.Connect(backend);
        using var model = Adapt(http);
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var host = await LoopbackHost.StartAsync(Host(model), id, secret, default);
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

    var start = new ProcessStartInfo("dotnet")
    {
        ArgumentList = { typeof(Terminal).Assembly.Location, "--host", backend.AbsoluteUri, id.ToString() },
        RedirectStandardInput = true,
        RedirectStandardOutput = true
    };
    if (acceptance) start.ArgumentList.Insert(1, "--phase-b");
    using var child = Process.Start(start)!;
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
