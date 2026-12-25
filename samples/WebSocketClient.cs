// Run from the repository root after building the solution. Disposable demo only.
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

var directory = Directory.CreateTempSubdirectory();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
using var host = Process.Start(new ProcessStartInfo("dotnet")
{
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    ArgumentList = { "samples/AgentFletch.WebSockets/bin/Debug/net10.0/AgentFletch.WebSockets.dll", directory.FullName }
})!;
try
{
    var secret = RandomNumberGenerator.GetBytes(32);
    await host.StandardInput.BaseStream.WriteAsync(secret, token);
    host.StandardInput.Close();
    var address = new Uri(await host.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException());
    if (address.Scheme != "ws" || address.Host != "127.0.0.1")
        throw new InvalidDataException();

    using var socket = new ClientWebSocket();
    socket.Options.Proxy = null;
    socket.Options.SetRequestHeader("Authorization", "Bearer " + Convert.ToBase64String(secret));
    await socket.ConnectAsync(address, token);
    var prompt = """{"id":"p","type":"prompt","message":"Hello 😀"}"""u8.ToArray();
    await socket.SendAsync(prompt.AsMemory(), WebSocketMessageType.Text, true, token);
    var buffer = new byte[8 * 1024 * 1024 + 1];
    while (true)
    {
        int length = 0;
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            length += frame.Count;
            if (frame.MessageType != WebSocketMessageType.Text || length == buffer.Length)
                throw new InvalidDataException();
        } while (!frame.EndOfMessage);
        var item = JsonElement.Parse(buffer.AsSpan(0, length));
        Console.WriteLine(item.GetRawText());
        var type = item.GetProperty("type").GetString();
        if (type == "response" && !item.GetProperty("success").GetBoolean())
            throw new InvalidOperationException("Prompt rejected.");
        if (type == "agent_settled")
            break;
    }
    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", token);
}
finally
{
    // This parent owns the disposable echo process and all its data.
    if (!host.HasExited)
        host.Kill();
    await host.WaitForExitAsync();
    directory.Delete(true);
}
