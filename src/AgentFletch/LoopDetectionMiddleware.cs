using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentFletch;

/// <summary>Stop before repeating a consecutive unchanged operation after the
/// configured number of identical outcomes. Run limits still apply to polling.</summary>
public sealed class LoopDetectionMiddleware
{
    private readonly FrozenSet<string> _polling;
    public int MaxUnchanged { get; }

    public LoopDetectionMiddleware(int maxUnchanged, IEnumerable<string>? pollingTools = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUnchanged, 2);
        MaxUnchanged = maxUnchanged;
        _polling = (pollingTools ?? []).ToFrozenSet(StringComparer.Ordinal);
    }

    internal sealed class Tracker(LoopDetectionMiddleware policy)
    {
        private string? _lastCall;
        private string? _lastResult;
        private int _count;

        public bool Block(ToolCallBlock call)
        {
            var key = Key(call);
            if (_lastCall != key)
            {
                _count = 0;
                _lastCall = key;
            }
            return _count >= policy.MaxUnchanged && !policy._polling.Contains(call.Name);
        }

        public void Observe(ToolResultBlock result)
        {
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(result.Text)));
            key = (result.IsError ? "error:" : "result:") + key;
            _count = key == _lastResult ? _count + 1 : 1;
            _lastResult = key;
        }
    }

    // Compare the effective operation after typed middleware. Ignore object order,
    // retain array order, and never round distinct numeric representations.
    internal static string Key(ToolCallBlock call)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(call.Name);
            Write(writer, call.Arguments);
            writer.WriteEndArray();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                Write(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var element in value.EnumerateArray()) Write(writer, element);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }
}
