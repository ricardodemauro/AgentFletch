using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentFletch.Protocol;

internal sealed record Command(string Type, string? Id = null, string? Message = null,
    string? StreamingBehavior = null, string? Mode = null, string? Error = null)
{
    public Response Reply(object? data = null) => new(Type, Id, true, data);
    public Response Fail(string reason) => new(Type, Id, false, Error: reason);
}

internal sealed record Response(string Command, string? Id, bool Success, object? Data = null, string? Error = null)
{
    public string Type => "response";
}

internal static class PiCodec
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static Command Decode(ReadOnlySpan<byte> bytes)
    {
        var invalid = new Command("parse", Error: "Failed to parse command.");
        if (bytes.Length > PiConnection.MaxCommandBytes)
            return invalid;
        try
        {
            Utf8.GetCharCount(bytes);
            var root = JsonElement.Parse(bytes, new() { MaxDepth = 16, AllowDuplicateProperties = false });
            if (root.ValueKind != JsonValueKind.Object)
                return invalid;
            string? Read(string key) => root.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var type = Read("type");
            var id = Read("id");
            if (string.IsNullOrEmpty(type) || type.Length > 256 || id?.Length > 256 ||
                (id == null && root.TryGetProperty("id", out _)))
                return invalid;

            var command = new Command(type, id);
            var bad = command with { Error = "Unsupported or invalid input." };
            bool input = type is "prompt" or "steer" or "follow_up";
            bool mode = type is "set_steering_mode" or "set_follow_up_mode";
            if (!input && !mode && type is not ("abort" or "clear_queue" or "new_session" or "get_messages" or "get_state"))
                return command with { Error = "Unsupported command." };

            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "id" or "type":
                    case "message" when input:
                    case "mode" when mode:
                    case "images" when input && property.Value.ValueKind == JsonValueKind.Array &&
                        property.Value.GetArrayLength() == 0:
                        break;
                    case "streamingBehavior" when type == "prompt" && Read("streamingBehavior") is "steer" or "followUp":
                        break;
                    default:
                        return bad;
                }
            }
            var message = Read("message");
            if (input && (string.IsNullOrWhiteSpace(message) || message.TrimStart().StartsWith('/')) ||
                mode && Read("mode") is not ("all" or "one-at-a-time"))
                return bad;
            return command with { Message = message, Mode = Read("mode"), StreamingBehavior = Read("streamingBehavior") };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return invalid;
        }
    }

    public static byte[] Encode(object record)
    {
        using var output = new RecordStream();
        JsonSerializer.Serialize(output, record, Options);
        return output.ToArray();
    }

    private sealed class RecordStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        private void Check(int count)
        {
            if (Length + count > MaxBytes)
                throw new InvalidDataException();
        }
    }
}
