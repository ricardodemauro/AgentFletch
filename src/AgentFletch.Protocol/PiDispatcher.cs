using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AgentFletch.Protocol;

/// <summary>Share one host across transports for a store and agent. Only attach
/// threads the host has authorized for both reading and execution.</summary>
public sealed class PiDispatcher
{
    internal readonly IQueuedAgentStore Store;
    internal readonly AgentDefinition Agent;
    internal readonly PiModel Model;
    private readonly ConcurrentDictionary<Guid, PiSession> _sessions = new();

    public PiDispatcher(IQueuedAgentStore store, AgentDefinition agent, PiModel model)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Api);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Model);
        Store = store;
        Agent = agent;
        Model = model;
    }

    public Task<PiConnection> AttachAsync(Guid authorizedThread, CancellationToken token = default) =>
        AttachAsync(authorizedThread, allowNewSession: true, token);

    public async Task<PiConnection> AttachAsync(Guid authorizedThread, bool allowNewSession, CancellationToken token)
    {
        var snapshot = await Store.ReadAsync(authorizedThread, token);
        if (snapshot.LinkedRootId != null || snapshot.Handoffs != null || snapshot.Thread.AgentId != Agent.Id)
            throw new InvalidOperationException("Incompatible session.");
        var session = Session(authorizedThread);
        var connection = new PiConnection(session, allowNewSession);
        await session.Gate.WaitAsync(token);
        try
        {
            session.Attach(connection);
            return connection;
        }
        finally { session.Gate.Release(); }
    }

    /// <summary>Exclusive host only. After authorization and reconciliation, resume the
    /// exact observed idle queue. Admission is independent of subsequent client disconnects.</summary>
    public Task<bool> TryDrainAsync(Guid authorizedThread, QueueCondition expected, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return Session(authorizedThread).TryDrainAsync(expected, token);
    }

    /// <summary>For the exclusive session host on shutdown. Cancel local work and
    /// wait for settlement. Stop admitting commands before calling this.</summary>
    public Task StopSessionAsync(Guid authorizedThread) =>
        _sessions.TryGetValue(authorizedThread, out var session) ? session.StopAsync() : Task.CompletedTask;

    internal PiSession Session(Guid id) => _sessions.GetOrAdd(id, key => new PiSession(this, key));
}

/// <summary>One authorized binding. Continuously read output on a separate task.
/// Dispose on disconnect. The host owns accepted work independently of readers.</summary>
public sealed class PiConnection : IAsyncDisposable
{
    public const int MaxCommandBytes = 512 * 1024;
    private readonly TaskCompletionSource _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Signals loss of output immediately, even while the reader is blocked writing a record.</summary>
    public Task Closed => _closedSignal.Task;

    private readonly CancellationTokenSource _disconnected = new();
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _input = new(1, 1);
    private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(256);
    private long _bytes;
    private volatile PiSession _session;
    private volatile bool _closed;

    internal PiConnection(PiSession session, bool allowNewSession)
    {
        _session = session;
        AllowNewSession = allowNewSession;
    }

    internal bool AllowNewSession { get; }
    public Guid SessionId => _session.Id;
    internal void Bind(PiSession session) => _session = session;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var record in _output.Reader.ReadAllAsync(token))
        {
            Interlocked.Add(ref _bytes, -record.Length);
            yield return record;
        }
    }

    internal void Close()
    {
        _closed = true;
        _ = _disconnected.CancelAsync();
        _closedSignal.TrySetResult();
        _output.Writer.TryComplete();
    }

    internal void Send(byte[] record)
    {
        if (!_closed && (Interlocked.Add(ref _bytes, record.Length) > 2L * PiCodec.MaxBytes ||
            !_output.Writer.TryWrite(record)))
            Close();
    }

    internal void Respond(Response response)
    {
        try { Send(PiCodec.Encode(response)); }
        catch (InvalidDataException)
        {
            Send(PiCodec.Encode(new Response(response.Command, response.Id, false, Error: "Response too large.")));
        }
    }

    public async Task DispatchAsync(ReadOnlyMemory<byte> record, CancellationToken token = default)
    {
        await _input.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var command = PiCodec.Decode(record.Span);
            if (command.Id is { } id && (_ids.Count >= 4096 || !_ids.Add(id)))
                Respond(command.Fail("Duplicate ID or connection ID limit reached."));
            else if (command.Error is { } error)
                Respond(command.Fail(error));
            else
            {
                using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, _disconnected.Token);
                await _session.DispatchAsync(this, command, admission.Token);
            }
        }
        finally { _input.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _input.WaitAsync();
        try { _session.Detach(this); }
        finally { _input.Release(); }
    }
}
