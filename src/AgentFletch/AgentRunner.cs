namespace AgentFletch;

/// <summary>Runner API skeleton. Run execution is reserved for the streaming engine.</summary>
public sealed class AgentRunner(IAgentStore store)
{
    private readonly IAgentStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        cancellationToken.ThrowIfCancellationRequested();
        return _store.CreateThreadAsync(agentId, cancellationToken);
    }

    /// <summary>Cancellation before acceptance throws. After acceptance, cancellation
    /// or early disposal requests cooperative shutdown of the owned run. A consumer
    /// that keeps reading receives a single RunEnded with the committed outcome.</summary>
    /// <exception cref="NotSupportedException">Execution is not implemented yet.</exception>
    public IAsyncEnumerable<AgentEvent> StreamAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("The streaming engine is not implemented yet.");
    }

    public async Task<RunResult> RunAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default)
    {
        await foreach (var item in StreamAsync(agent, threadId, input, cancellationToken))
        {
            if (item is RunEnded ended)
                return ended.Result;
        }

        throw new InvalidOperationException("The stream ended without a run result.");
    }
}
