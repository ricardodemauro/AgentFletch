using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace AgentFletch.Protocol;

internal sealed class PiSession
{
    private readonly PiDispatcher _host;
    private readonly AgentRunner _runner;
    private readonly SessionStore _store;
    private readonly ConcurrentDictionary<PiConnection, byte> _clients = new();
    private CancellationTokenSource? _stop;
    private Task<bool>? _episode;
    internal Guid Id { get; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal PiSession(PiDispatcher host, Guid id)
    {
        Id = id;
        _host = host;
        _store = new(host.Store, this);
        _runner = new(_store);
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

    private Guid? _owner;
    private ImmutableArray<QueuedInput> _pendingUpdate;

    // The runner emits QueueChanged after the preceding turn's committed messages.
    // Keep one snapshot under Gate, including any newer mutations while the pump
    // catches up. No producer waits for the consumer while holding a lock.
    internal void Claimed(InputClaim claim)
    {
        _owner = claim.Run.Id;
        _pendingUpdate = claim.Remaining;
    }

    private void QueueUpdate(ImmutableArray<QueuedInput> inputs)
    {
        if (!_pendingUpdate.IsDefault)
            _pendingUpdate = inputs;
        else
            PublishQueue(inputs);
    }

    private void PublishQueue(ImmutableArray<QueuedInput> inputs) => Emit(new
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
            if (command.Type == "abort" && _episode != null)
            {
                wait = _episode;
                _ = CancelAsync(_stop!);
            }
            else
                await DispatchCommandAsync(client, command, token);
        }
        catch (Exception)
        {
            client.Respond(command.Fail("Command failed."));
        }
        finally { Gate.Release(); }

        if (wait != null)
            client.Respond(await wait.WaitAsync(token) ? command.Reply() : command.Fail("Settlement failed."));
    }

    private async Task DispatchCommandAsync(PiConnection client, Command command, CancellationToken token)
    {
        var state = await _host.Store.ReadAsync(Id, token);
        var busy = _episode != null || state.Thread.ActiveRunId != null;
        // A lease from another host is observable, never ours to mutate.
        if (state.Thread.ActiveRunId != _owner && command.Type is not ("get_state" or "get_messages"))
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
                var reply = PiCodec.Encode(command.Reply(new
                {
                    steering = Select(state.PendingInputs, QueuedInputKind.Steering),
                    followUp = Select(state.PendingInputs, QueuedInputKind.FollowUp)
                }));
                var removed = await _host.Store.ClearQueueAsync(Id, new(state.Thread, state.PendingInputs), token);
                client.Send(reply);
                if (!removed.IsEmpty)
                    QueueUpdate([]);
                break;
            case "abort" when !busy:
                client.Respond(command.Reply());
                break;
            case "prompt" when !busy && state.PendingInputs.IsEmpty:
                await StartAsync(client, command, token);
                break;
            case "steer" or "follow_up" or "prompt" when _episode != null &&
                !_stop!.IsCancellationRequested && (command.Type != "prompt" || command.StreamingBehavior != null):
                var kind = command.Type == "steer" || command.StreamingBehavior == "steer"
                    ? QueuedInputKind.Steering : QueuedInputKind.FollowUp;
                await _host.Agent.RequireCurrentReadScopeAsync(token);
                var item = await _host.Store.EnqueueAsync(Id, _host.Agent.Id, kind, command.Message!, command.Id,
                    _host.Agent.Limits, new(state.Thread, state.PendingInputs), token);
                client.Respond(command.Reply(new { disposition = "queued" }));
                QueueUpdate(state.PendingInputs.Add(item));
                break;
            default:
                client.Respond(command.Fail("Command unavailable in current session state."));
                break;
        }
    }

    internal async Task<bool> TryDrainAsync(QueueCondition expected, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (_episode != null)
                return false;
            var state = await _host.Store.ReadAsync(Id, token);
            if (state.Thread != expected.Thread || state.Thread.ActiveRunId != null ||
                state.Thread.AgentId != _host.Agent.Id || state.LinkedRootId != null || state.Handoffs != null ||
                state.PendingInputs.IsEmpty || !state.PendingInputs.SequenceEqual(expected.Pending) ||
                state.Invocations.Any(i => i.Status is InvocationStatus.Executing or InvocationStatus.Uncertain))
                return false;

            var stop = new CancellationTokenSource();
            var stream = _runner.DrainAsync(_host.Agent, Id, stop.Token).GetAsyncEnumerator();
            try
            {
                _store.Admission = token;
                if (!await stream.MoveNextAsync() || stream.Current is not RunStarted started)
                    return false;
                _owner = started.RunId;
                _stop = stop;
            }
            finally
            {
                _store.Admission = null;
                if (_stop == null)
                {
                    _owner = null;
                    _pendingUpdate = default;
                    stop.Dispose();
                    await stream.DisposeAsync();
                }
            }
            _episode = PumpAsync(stream, queued: true);
            return true;
        }
        finally { Gate.Release(); }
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

    private async Task StartAsync(PiConnection client, Command command, CancellationToken admission)
    {
        var stop = new CancellationTokenSource();
        IAsyncEnumerator<AgentEvent>? stream = null;
        try
        {
            stream = _runner.StreamAsync(_host.Agent, Id, command.Message!, stop.Token, admission).GetAsyncEnumerator();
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
        _owner = stream.Current.RunId;
        _stop = stop;
        client.Respond(command.Reply(new { disposition = "started" }));
        _episode = PumpAsync(stream);
    }

    private async Task<bool> PumpAsync(IAsyncEnumerator<AgentEvent> stream, bool queued = false)
    {
        await Task.Yield();
        var events = new PiEvents(_host.Model, Emit);
        bool complete = false;
        try
        {
            await using (stream)
            {
                // Drain emits each claimed input itself, including batched inputs.
                var initial = queued ? null : (await _host.Store.ReadAsync(Id, CancellationToken.None)).Messages[^1];
                do
                {
                    var dispatched = stream.Current is ToolStarted tool && await tool.Dispatched;
                    await Gate.WaitAsync();
                    try
                    {
                        // A new queued run follows a fully consumed agent_end.
                        // Publish its claim before agent_start. Within a run the
                        // QueueChanged marker follows the completed turn.
                        if (!_pendingUpdate.IsDefault && stream.Current is RunStarted or QueueChanged)
                        {
                            PublishQueue(_pendingUpdate);
                            _pendingUpdate = default;
                        }
                        events.Handle(stream.Current, initial, dispatched);
                    }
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
                _owner = null;
                _pendingUpdate = default;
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
