using System.Collections.Immutable;
using System.Text.Json;

namespace AgentFletch;

/// <summary>Ordered transcript content. Only complete calls belong in history.</summary>
public abstract class MessageBlock
{
    private protected MessageBlock() { }
}

public sealed class TextBlock(string text) : MessageBlock
{
    public string Text { get; } = text ?? throw new ArgumentNullException(nameof(text));
}

public sealed class ToolCallBlock : MessageBlock
{
    public ToolCallBlock(string callId, string name, JsonElement arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a complete JSON object.", nameof(arguments));

        CallId = callId;
        Name = name;
        Arguments = arguments.Clone();
    }

    public string CallId { get; }
    public string Name { get; }
    public JsonElement Arguments { get; }
}

/// <summary>A correlated reply, including rejections where no tool executed.</summary>
public sealed class ToolResultBlock : MessageBlock
{
    public ToolResultBlock(string callId, string name, string text, bool isError, JsonElement? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(text);
        CallId = callId;
        Name = name;
        Text = text;
        IsError = isError;
        Details = details?.Clone();
    }

    public string CallId { get; }
    public string Name { get; }
    public string Text { get; }
    public bool IsError { get; }
    public JsonElement? Details { get; }
}

/// <summary>A complete transcript entry with a stable, thread-local ordinal.</summary>
public sealed class AgentMessage
{
    public AgentMessage(Guid threadId, Guid runId, long ordinal, DateTimeOffset createdAt,
        MessageRole role, IEnumerable<MessageBlock> content)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentNullException.ThrowIfNull(content);
        ThreadId = threadId;
        RunId = runId;
        Ordinal = ordinal;
        CreatedUtc = createdAt.ToUniversalTime();
        Role = role;
        Content = content.ToImmutableArray();

        if (Content.IsEmpty || Content.Any(block => !MatchesRole(block, role)))
            throw new ArgumentException("Message content must be nonempty and match its role.", nameof(content));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in Content.OfType<ToolCallBlock>())
            if (!ids.Add(call.CallId))
                throw new ArgumentException("Duplicate tool call ID.", nameof(content));
    }

    public Guid ThreadId { get; }
    public Guid RunId { get; }
    public long Ordinal { get; }
    public DateTimeOffset CreatedUtc { get; }
    public MessageRole Role { get; }
    public ImmutableArray<MessageBlock> Content { get; }

    private static bool MatchesRole(MessageBlock block, MessageRole role) => role switch
    {
        MessageRole.User => block is TextBlock,
        MessageRole.Assistant => block is TextBlock or ToolCallBlock,
        MessageRole.Tool => block is ToolResultBlock,
        _ => false
    };
}
