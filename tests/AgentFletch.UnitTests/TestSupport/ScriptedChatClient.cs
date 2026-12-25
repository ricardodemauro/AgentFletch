using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests.TestSupport;

internal sealed class ChatBarrier
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Entered => _entered.Task;
    public void Release() => _released.TrySetResult();

    internal Task WaitAsync(CancellationToken token)
    {
        _entered.TrySetResult();
        return _released.Task.WaitAsync(token);
    }
}

// One script per request in arrival order. A fault or barrier follows any initial updates.
internal sealed record ChatScript(ImmutableArray<ChatResponseUpdate> Updates,
    ChatBarrier? Barrier = null, Exception? Fault = null)
{
    public static ChatScript Full(ChatResponse response) => new([.. response.ToChatResponseUpdates()]);
}

internal sealed record ChatRequest(ImmutableArray<ChatMessage> Messages, ChatOptions? Options, bool Streaming);

internal sealed class ScriptedChatClient(params ChatScript[] scripts) : IChatClient
{
    private readonly Queue<ChatScript> _scripts = new(scripts);
    private readonly List<ChatRequest> _requests = [];

    public ImmutableArray<ChatRequest> Requests
    {
        get
        {
            lock (_scripts)
                return [.. _requests];
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        PlayAsync(messages, options, false, cancellationToken).ToChatResponseAsync(cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        PlayAsync(messages, options, true, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> PlayAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options, bool streaming, [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new ChatRequest([.. messages.Select(Snapshot)], options?.Clone(), streaming);
        ChatScript script;
        lock (_scripts)
        {
            _requests.Add(request);
            if (_scripts.Count == 0)
                throw new InvalidOperationException("No remaining chat script.");
            script = _scripts.Dequeue();
        }

        foreach (var update in script.Updates)
        {
            token.ThrowIfCancellationRequested();
            yield return update;
        }

        if (script.Barrier is not null)
            await script.Barrier.WaitAsync(token);

        token.ThrowIfCancellationRequested();
        if (script.Fault is not null)
            throw script.Fault;
    }

    // Capture the transcript even if the caller reuses its message/content lists.
    // Individual content objects and provider metadata are treated as read-only.
    private static ChatMessage Snapshot(ChatMessage message)
    {
        var snapshot = message.Clone();
        snapshot.Contents = [.. message.Contents];
        return snapshot;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
