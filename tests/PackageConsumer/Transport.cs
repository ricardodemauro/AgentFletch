using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch.Protocol;
using AgentFletch.WebSockets;

internal static class Transport
{
    private const string Prompt = """{"type":"prompt","id":"p","message":"city"}""";

    public static async Task Pipe(Uri endpoint, string path, Guid id, CancellationToken token)
    {
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Transport).Assembly.Location, "stdio", endpoint.AbsoluteUri, path, id.ToString() },
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            await child.StandardInput.WriteLineAsync(Prompt);
            await Verify(async () => JsonElement.Parse(await child.StandardOutput.ReadLineAsync(token)
                ?? throw new EndOfStreamException()));
            child.StandardInput.Close();
            if (await child.StandardOutput.ReadLineAsync(token) != null)
                throw new InvalidOperationException("Trailing records.");
            await child.WaitForExitAsync(token);
            if (child.ExitCode != 0)
                throw new InvalidOperationException("stdio failed.");
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    public static async Task Socket(PiDispatcher dispatcher, Guid id, CancellationToken token)
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var host = await LoopbackHost.StartAsync(dispatcher, id, secret, token);
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Convert.ToBase64String(secret));
        await socket.ConnectAsync(host.Endpoint, token);

        async Task<JsonElement> Read()
        {
            var bytes = new byte[65536];
            int size = 0;
            while (size < bytes.Length)
            {
                var frame = await socket.ReceiveAsync(bytes.AsMemory(size), token);
                if (frame.MessageType != WebSocketMessageType.Text)
                    throw new InvalidDataException();
                size += frame.Count;
                if (frame.EndOfMessage)
                    return JsonElement.Parse(bytes.AsSpan(0, size));
            }
            throw new InvalidDataException("Oversized fixture record.");
        }

        await socket.SendAsync("""{"type":"get_messages","id":"h"}"""u8.ToArray().AsMemory(),
            WebSocketMessageType.Text, true, token);
        var history = (await Read()).GetProperty("data").GetProperty("messages");
        if (history.GetArrayLength() != 4 || history[2].GetProperty("toolCallId").GetString() != "call_fixture")
            throw new InvalidDataException("Missing stdio turn.");
        await socket.SendAsync(Encoding.UTF8.GetBytes(Prompt).AsMemory(), WebSocketMessageType.Text, true, token);
        await Verify(Read);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", token);
    }

    private static async Task Verify(Func<Task<JsonElement>> read)
    {
        var reply = await read();
        if (reply.GetProperty("type").GetString() != "response" || reply.GetProperty("id").GetString() != "p" ||
            !reply.GetProperty("success").GetBoolean() || reply.GetProperty("data").GetProperty("disposition").GetString() != "started")
            throw new InvalidDataException("Prompt was not accepted.");
        var calls = new List<string>();
        string text = "";
        while (true)
        {
            var record = await read();
            var type = record.GetProperty("type").GetString();
            if (type is "tool_execution_start" or "tool_execution_end")
            {
                if (record.GetProperty("toolCallId").GetString() != "call_fixture")
                    throw new InvalidDataException("Unpaired tool.");
                calls.Add(type);
            }
            if (type == "message_update")
            {
                var update = record.GetProperty("assistantMessageEvent");
                if (update.GetProperty("type").GetString() == "text_delta")
                    text += update.GetProperty("delta").GetString();
            }
            if (type == "agent_settled")
            {
                if (record.GetProperty("aborted").GetBoolean() || text != "Hello world" ||
                    calls is not ["tool_execution_start", "tool_execution_end"])
                    throw new InvalidDataException("Unexpected episode.");
                return;
            }
        }
    }
}
