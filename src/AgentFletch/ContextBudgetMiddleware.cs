using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Final request admission based on estimated input plus an explicit
/// response reserve. Provider output limits and billing remain host responsibilities.</summary>
public sealed class ContextBudgetMiddleware
{
    public int WindowTokens { get; }
    public int ResponseReserve { get; }
    public int BytesPerToken { get; }

    public ContextBudgetMiddleware(int windowTokens, int responseReserve, int bytesPerToken = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(responseReserve);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(windowTokens, responseReserve);
        ArgumentOutOfRangeException.ThrowIfLessThan(bytesPerToken, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytesPerToken, 4);
        WindowTokens = windowTokens;
        ResponseReserve = responseReserve;
        BytesPerToken = bytesPerToken;
    }

    public long EstimateInputTokens(AgentDefinition agent, IEnumerable<ChatMessage> context)
    {
        long bytes = 0;
        static long Size(string? text) => text == null ? 0 : Encoding.UTF8.GetByteCount(text);
        foreach (var tool in agent.Declarations)
            bytes += 32 + Size(tool.Name) + Size(tool.Description) + Size(tool.JsonSchema.GetRawText());
        foreach (var message in context)
        {
            bytes += 16 + Size(message.Role.Value);
            foreach (var content in message.Contents)
                bytes += content switch
                {
                    TextContent text => Size(text.Text),
                    FunctionCallContent call => 32 + Size(call.CallId) + Size(call.Name) +
                        JsonSerializer.SerializeToUtf8Bytes(call.Arguments).Length,
                    FunctionResultContent { Result: string result } item => 16 + Size(item.CallId) + Size(result),
                    _ => throw new InvalidDataException("Unsupported model content.")
                };
        }
        return (bytes + BytesPerToken - 1) / BytesPerToken;
    }
}
