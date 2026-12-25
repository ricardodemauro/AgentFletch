using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Usage: AgentFletch.Stdio PRIVATE_DIRECTORY [SESSION_GUID]");
    return 1;
}

try
{
    var store = await SqliteAgentStore.OpenAsync(args[0]);
    using var client = new EchoClient();
    var agent = new AgentDefinition("echo", "", client);
    var id = args.Length == 2 ? Guid.Parse(args[1]) : (await new AgentRunner(store).CreateThreadAsync(agent.Id)).Id;
    return await StdioHost.RunAsync(new PiDispatcher(store, agent, new("local", "sample", "echo")), id);
}
catch (Exception)
{
    Console.Error.WriteLine("Unable to open stdio session.");
    return 1;
}

// Offline sample only. A consuming application supplies its own configured IChatClient.
file sealed class EchoClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, messages.Last().Text))
        { FinishReason = ChatFinishReason.Stop });

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
