using Microsoft.Extensions.AI;

internal sealed class OutlineClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var lines = messages.Last().Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outline = string.Join("\n", lines.Select((line, index) => $"{index + 1}. {line}"));
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, outline))
        { FinishReason = ChatFinishReason.Stop });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = (await GetResponseAsync(messages, options, cancellationToken)).Messages.Single().Text;
        var size = Math.Max(2, text.Length / 48);
        for (var i = 0; i < text.Length;)
        {
            var end = Math.Min(i + size, text.Length);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
                end++;
            await Task.Delay(100, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, text[i..end])
            { FinishReason = end == text.Length ? ChatFinishReason.Stop : null };
            i = end;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
