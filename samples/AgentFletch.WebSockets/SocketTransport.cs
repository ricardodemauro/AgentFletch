using System.Net.WebSockets;
using System.Threading.Channels;
using AgentFletch.Protocol;

namespace AgentFletch.WebSockets;

internal static class SocketTransport
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(WebSocket socket, PiConnection connection, int limit, CancellationToken token,
        Func<bool>? stillAuthorized = null, Func<ReadOnlyMemory<byte>, byte[]?>? project = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var commands = Channel.CreateBounded<byte[]>(32);
        var receive = ReceiveAsync(socket, commands.Writer, limit, stop.Token);
        var send = SendAsync(socket, connection, stop.Token, stillAuthorized, project);
        // A synchronous SQLite operation must not delay observing a peer close.
        var dispatch = Task.Run(() => DispatchAsync(commands.Reader, connection, stop.Token, stillAuthorized));
        try
        {
            var first = await Task.WhenAny(receive, send, dispatch, connection.Closed);
            stop.Cancel();
            // Only close gracefully after the sole writer has stopped. Cancellation
            // of an in-flight socket operation may already have aborted the socket.
            if (first == receive && receive.IsCompletedSuccessfully)
            {
                await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(Deadline);
                    await socket.CloseOutputAsync(await receive, null, timeout.Token);
                }
            }
        }
        finally
        {
            stop.Cancel();
            if (socket.State != WebSocketState.Closed && socket.State != WebSocketState.CloseSent)
                socket.Abort();
            await Task.WhenAll(receive, send, dispatch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task DispatchAsync(ChannelReader<byte[]> commands, PiConnection connection, CancellationToken token,
        Func<bool>? stillAuthorized)
    {
        await foreach (var command in commands.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (stillAuthorized?.Invoke() == false)
                return;
            await connection.DispatchAsync(command, token);
        }
    }

    private static async Task SendAsync(WebSocket socket, PiConnection connection, CancellationToken token,
        Func<bool>? stillAuthorized, Func<ReadOnlyMemory<byte>, byte[]?>? project)
    {
        await foreach (var record in connection.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (stillAuthorized?.Invoke() == false)
                return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Deadline);
            ReadOnlyMemory<byte> output = record;
            if (project != null)
            {
                if (project(record) is not { } filtered) continue;
                output = filtered;
            }
            await socket.SendAsync(output, WebSocketMessageType.Text, true, timeout.Token);
        }
    }

    private static async Task<WebSocketCloseStatus> ReceiveAsync(WebSocket socket, ChannelWriter<byte[]> commands,
        int limit, CancellationToken token)
    {
        // One extra byte distinguishes overflow from an empty final fragment.
        var buffer = new byte[limit + 1];
        int length = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            if (frame.MessageType == WebSocketMessageType.Close)
                return WebSocketCloseStatus.NormalClosure;
            if (frame.MessageType != WebSocketMessageType.Text)
                return WebSocketCloseStatus.InvalidMessageType;
            length += frame.Count;
            if (length > limit)
                return WebSocketCloseStatus.MessageTooBig;
            if (!frame.EndOfMessage)
                continue;
            if (!commands.TryWrite(buffer[..length]))
                return WebSocketCloseStatus.PolicyViolation;
            length = 0;
        }
    }
}
