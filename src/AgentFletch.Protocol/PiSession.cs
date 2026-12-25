using System.Collections.Concurrent;

namespace AgentFletch.Protocol;

internal sealed class PiSession
{
    private readonly PiDispatcher _host;
    private readonly AgentRunner _runner;
    private readonly ConcurrentDictionary<PiConnection, byte> _clients = new();
    private CancellationTokenSource? _stop;
    private Task<bool>? _episode;
    internal Guid Id { get; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal PiSession(PiDispatcher host, Guid id)
    {
        Id = id;
        _host = host;
        _runner = new(new SessionStore(host.Store, this));
    }

    internal void Attach(PiConnection client) => _clients.TryAdd(client, 0);
    internal void Detach(PiConnection client) => _clients.TryRemove(client, out _);

    private void Emit(object value)
    {
        try
        {
            var record = PiCodec.Encode(value);
            foreach (var client in _clients.Keys)
                client.Send(record);
        }
        catch (Exception)
        {
            // Loss of event delivery must never truncate or repeat the runner.
            Disconnect();
        }
    }

    private void Disconnect()
    {
        foreach (var client in _clients.Keys)
            client.Close();
    }

    private static string Mode(QueueMode mode) => mode == QueueMode.All ? "all" : "one-at-a-time";

    private static string[] Select(IEnumerable<QueuedInput> inputs, QueuedInputKind kind) =>
        [.. inputs.Where(item => item.Kind == kind).Select(item => item.Text)];

    internal void QueueUpdate(IEnumerable<QueuedInput> inputs) => Emit(new
    {
        type = "queue_update",
        steering = Select(inputs, QueuedInputKind.Steering),
        followUp = Select(inputs, QueuedInputKind.FollowUp)
    });

    internal QueueModes Modes => _runner.Modes;

    internal async Task DispatchAsync(PiConnection client, Command command, CancellationToken token)
    {
        Task<bool>? wait = null;
        await Gate.WaitAsync(token);
        try
        {
            var state = await _host.Store.ReadAsync(Id, token);
            var busy = _episode != null || state.Thread.ActiveRunId != null;
            // A lease from another host is observable, never ours to mutate.
            if (_episode == null && busy && command.Type is not ("get_state" or "get_messages"))
            {
                client.Respond(command.Fail("Session has another owner."));
                return;
            }
            switch (command.Type)
            {
                case "get_state":
                    client.Respond(command.Reply(new
                    {
                        sessionId = Id,
                        thinkingLevel = "off",
                        isStreaming = busy,
                        isCompacting = false,
                        autoCompactionEnabled = false,
                        steeringMode = Mode(Modes.Steering),
                        followUpMode = Mode(Modes.FollowUp),
                        messageCount = state.Messages.Sum(PiMessages.MessageCount),
                        pendingMessageCount = state.PendingInputs.Length
                    }));
                    break;
                case "get_messages":
                    client.Respond(command.Reply(new { messages = state.Messages.SelectMany(m => PiMessages.Map(_host.Model, m)) }));
                    break;
                case "set_steering_mode":
                case "set_follow_up_mode":
                    var mode = command.Mode == "all" ? QueueMode.All : QueueMode.OneAtATime;
                    _runner.Modes = command.Type == "set_steering_mode"
                        ? Modes with { Steering = mode } : Modes with { FollowUp = mode };
                    client.Respond(command.Reply());
                    break;
                case "new_session" when client.AllowNewSession && !busy && state.PendingInputs.IsEmpty:
                    var thread = await _runner.CreateThreadAsync(_host.Agent.Id, token);
                    var next = _host.Session(thread.Id);
                    Detach(client);
                    client.Bind(next);
                    next.Attach(client);
                    client.Respond(command.Reply(new { cancelled = false }));
                    break;
                case "clear_queue":
                    // A custom store or queue limit may exceed the wire limit.
                    // Check representability before discarding recoverable input.
                    Response Cleared(IEnumerable<QueuedInput> inputs) => command.Reply(new
                    {
                        steering = Select(inputs, QueuedInputKind.Steering),
                        followUp = Select(inputs, QueuedInputKind.FollowUp)
                    });
                    var reply = PiCodec.Encode(Cleared(state.PendingInputs));
                    var removed = await _runner.ClearQueueAsync(Id, token);
                    if (removed.SequenceEqual(state.PendingInputs))
                        client.Send(reply);
                    else
                        client.Respond(Cleared(removed));
                    if (!removed.IsEmpty)
                        QueueUpdate([]);
                    break;
                case "abort" when _episode != null:
                    wait = _episode;
                    _ = CancelAsync(_stop!);
                    break;
                case "abort" when !busy:
                    client.Respond(command.Reply());
                    break;
                case "prompt" when !busy && state.PendingInputs.IsEmpty:
                    await StartAsync(client, command);
                    break;
                case "steer" or "follow_up" or "prompt" when _episode != null &&
                    !_stop!.IsCancellationRequested && (command.Type != "prompt" || command.StreamingBehavior != null):
                    var kind = command.Type == "steer" || command.StreamingBehavior == "steer"
                        ? QueuedInputKind.Steering : QueuedInputKind.FollowUp;
                    var item = await _runner.EnqueueAsync(_host.Agent, Id, kind, command.Message!, command.Id, token);
                    client.Respond(command.Reply(new { disposition = "queued" }));
                    QueueUpdate(state.PendingInputs.Add(item));
                    break;
                default:
                    client.Respond(command.Fail("Command unavailable in current session state."));
                    break;
            }
        }
        catch (Exception)
        {
            client.Respond(command.Fail("Command failed."));
        }
        finally { Gate.Release(); }

        // A disconnected caller can stop waiting. Cancellation of the episode
        // and its lease settlement continue independently of this acknowledgement.
        if (wait != null)
            client.Respond(await wait.WaitAsync(token) ? command.Reply() : command.Fail("Settlement failed."));
    }

    internal async Task StopAsync()
    {
        Task<bool>? episode;
        await Gate.WaitAsync();
        try
        {
            episode = _episode;
            if (episode != null)
                _ = CancelAsync(_stop!);
        }
        finally { Gate.Release(); }
        if (episode != null && !await episode)
            throw new InvalidOperationException("Session did not settle.");
    }

    private static async Task CancelAsync(CancellationTokenSource stop)
    {
        try { await stop.CancelAsync(); }
        catch (AggregateException) { /* External callbacks cannot determine settlement. */ }
    }

    private async Task StartAsync(PiConnection client, Command command)
    {
        var stop = new CancellationTokenSource();
        IAsyncEnumerator<AgentEvent>? stream = null;
        try
        {
            stream = _runner.StreamAsync(_host.Agent, Id, command.Message!, stop.Token).GetAsyncEnumerator();
            if (!await stream.MoveNextAsync() || stream.Current is not RunStarted)
                throw new InvalidOperationException();
        }
        catch
        {
            stop.Dispose();
            if (stream != null)
                await stream.DisposeAsync();
            throw;
        }
        // The first yield follows acceptance and precedes model dispatch.
        _stop = stop;
        client.Respond(command.Reply(new { disposition = "started" }));
        _episode = PumpAsync(stream);
    }

    private async Task<bool> PumpAsync(IAsyncEnumerator<AgentEvent> stream)
    {
        await Task.Yield();
        var events = new PiEvents(_host.Model, Emit);
        bool complete = false;
        try
        {
            await using (stream)
            {
                var initial = (await _host.Store.ReadAsync(Id, CancellationToken.None)).Messages[^1];
                do
                {
                    var dispatched = stream.Current is ToolStarted tool && await tool.Dispatched;
                    await Gate.WaitAsync();
                    try { events.Handle(stream.Current, initial, dispatched); }
                    finally { Gate.Release(); }
                    initial = null;
                } while (await stream.MoveNextAsync());
            }
            complete = true;
        }
        catch (Exception)
        {
            // No reliable terminal event after a store failure. Require reattachment.
        }
        finally
        {
            await Gate.WaitAsync();
            try
            {
                _stop!.Dispose();
                _stop = null;
                _episode = null;
                if (complete)
                    Emit(new { type = "agent_settled", aborted = events.Aborted });
                else
                    Disconnect();
            }
            finally { Gate.Release(); }
        }
        return complete;
    }
}
