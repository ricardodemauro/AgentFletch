using System.Threading.Channels;
using AgentFletch.Protocol;
using Microsoft.Win32.SafeHandles;

namespace AgentFletch.Stdio;

/// <summary>Process entry point for one exclusively owned session. Return the
/// exit code directly from Main. OS pipe operations may outlive a failed session.</summary>
public static class StdioHost
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public static async Task<int> RunAsync(PiDispatcher dispatcher, Guid authorizedThread)
    {
        var connection = await dispatcher.AttachAsync(authorizedThread);
        var commands = Channel.CreateBounded<byte[]>(32);
        var interrupt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnInterrupt(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            interrupt.TrySetResult();
        }

        Console.CancelKeyPress += OnInterrupt;
        try
        {
            Console.Error.WriteLine($"Session {authorizedThread}");
            var input = Task.Factory.StartNew(() => Read(Console.OpenStandardInput(), commands.Writer),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // A blocked OS write may ignore cancellation. Watch it from outside the writer.
            using var stalled = new CancellationTokenSource();
            var timeout = Task.Delay(Timeout.Infinite, stalled.Token);
            var output = Task.Run(() => WriteAsync(connection, stalled));
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(stalled.Token);
            var dispatch = Task.Run(async () =>
            {
                await foreach (var command in commands.Reader.ReadAllAsync())
                {
                    if (output.IsCompleted || timeout.IsCompleted || interrupt.Task.IsCompleted || input.IsFaulted)
                        break;
                    await connection.DispatchAsync(command, admission.Token);
                }
            });
            var first = await Task.WhenAny(input, dispatch, output, connection.Closed, interrupt.Task, timeout);
            commands.Writer.TryComplete();
            var clean = first == input && input.IsCompletedSuccessfully;


            async Task ShutdownAsync()
            {
                try
                {
                    // Process complete records preceding EOF. A pending abort already
                    // requested cancellation and can itself block until settlement.
                    if (!clean)
                    {
                        await admission.CancelAsync();
                        await dispatcher.StopSessionAsync(connection.SessionId);
                    }
                    await dispatch;
                }
                finally
                {
                    await dispatcher.StopSessionAsync(connection.SessionId);
                    clean &= !connection.Closed.IsCompleted && !interrupt.Task.IsCompleted && !timeout.IsCompleted;
                    await connection.DisposeAsync();
                }
                await output;
            }

            await Task.Run(ShutdownAsync).WaitAsync(Deadline);
            if (clean)
                return 0;
            Console.Error.WriteLine("Stdio interrupted or delivery failed. Reconcile session state.");
            return 1;
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("Shutdown deadline exceeded. Settlement or delivery unknown. Reconcile before reuse.");
            return 2;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Stdio failed. Reconcile session state.");
            return 1;
        }
        finally { Console.CancelKeyPress -= OnInterrupt; }
    }

    private static void Read(Stream input, ChannelWriter<byte[]> commands)
    {
        var buffer = new byte[8192];
        var record = new byte[PiConnection.MaxCommandBytes + 1];
        int length = 0;
        bool overflow = false;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            foreach (var b in buffer.AsSpan(0, count))
            {
                if (b == '\n')
                {
                    if (length > 0 && record[length - 1] == '\r')
                        length--;
                    // Invalid records go through the same codec and parse response.
                    if (!commands.TryWrite(overflow ? [] : record[..length]))
                        throw new IOException("Input backlog exceeded.");
                    length = 0;
                    overflow = false;
                }
                else if (length < record.Length)
                    record[length++] = b;
                else
                    overflow = true;
            }
        }
        if (length != 0)
            throw new EndOfStreamException();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    private static async Task WriteAsync(PiConnection connection, CancellationTokenSource stalled)
    {
        // Console streams can silently swallow broken pipes. Use the redirected
        // descriptor directly so failures reach the shutdown coordinator.
        const int StdOutputHandle = -11;
        var handle = OperatingSystem.IsWindows() ? GetStdHandle(StdOutputHandle) : 1;
        using var output = new FileStream(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Write, 1);
        await foreach (var record in connection.ReadAllAsync())
        {
            stalled.CancelAfter(Deadline);
            output.Write(record.Span);
            output.WriteByte((byte)'\n');
            output.Flush();
            stalled.CancelAfter(Timeout.Infinite);
        }
    }
}
