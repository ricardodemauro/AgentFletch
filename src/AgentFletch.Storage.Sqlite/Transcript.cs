using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentFletch.Storage.Sqlite;

// Persist only the closed set of application blocks. Raw JSON strings preserve
// even explicit JSON null (distinct from absent result details).
internal static class Transcript
{
    private sealed record Block(string Kind, string? Text = null, string? Id = null,
        string? Name = null, string? Json = null, bool Error = false);

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static Block Encode(MessageBlock block) => block switch
    {
        TextBlock text => new("text", text.Text),
        ToolCallBlock call => new("call", null, call.CallId, call.Name, call.Arguments.GetRawText()),
        ToolResultBlock result => new("result", result.Text, result.CallId, result.Name,
            result.Details?.GetRawText(), result.IsError),
        _ => throw new ArgumentException("Unknown transcript block.")
    };

    private static MessageBlock Decode(Block block) => block.Kind switch
    {
        "text" => new TextBlock(block.Text!),
        "call" => new ToolCallBlock(block.Id!, block.Name!, JsonElement.Parse(block.Json!)),
        "result" => new ToolResultBlock(block.Id!, block.Name!, block.Text!, block.Error,
            block.Json is null ? null : JsonElement.Parse(block.Json)),
        _ => throw new InvalidDataException("Unknown transcript block.")
    };

    public static string EncodeResult(ToolResultBlock result) => JsonSerializer.Serialize(Encode(result), Options);

    public static ToolInvocation Read(InvocationRow row) => new(row.RunId,
        new(row.CallId, row.Name, JsonElement.Parse(row.Arguments)), row.Status,
        row.RequestedUtc, row.StartedUtc, row.EndedUtc,
        row.Result is null ? null : (ToolResultBlock)Decode(JsonSerializer.Deserialize<Block>(row.Result)!));

    public static MessageRow Write(AgentMessage message) => new()
    {
        ThreadId = message.ThreadId,
        RunId = message.RunId,
        Ordinal = message.Ordinal,
        Role = message.Role,
        CreatedUtc = message.CreatedUtc,
        Content = JsonSerializer.Serialize(message.Content.Select(Encode), Options)
    };

    public static AgentMessage Read(MessageRow row) => new(row.ThreadId, row.RunId, row.Ordinal,
        row.CreatedUtc, row.Role, JsonSerializer.Deserialize<Block[]>(row.Content)!.Select(Decode));
}
