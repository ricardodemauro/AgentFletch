using System.Buffers;
using System.Collections.Frozen;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Cached binding to one caller-owned tool. Only Declaration goes to the model.</summary>
public sealed class ToolDescriptor
{
    private const int MaxBytes = 64 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 32,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new ToolStringConverter() }
    };

    // Snapshot only. Leave the existing tool contract and output converters unchanged.
    private static readonly JsonSerializerOptions ArgumentJson = new(Json)
    {
        Converters = { new ArgumentValueConverter() }
    };

    internal sealed class Function(string name, string description, JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;
    }

    internal delegate ValueTask<JsonElement> PreparedCall(ToolContext context, CancellationToken token, TaskCompletionSource<bool>? dispatch = null);
    private delegate PreparedCall Binder(string arguments);
    private readonly Binder _bind;

    private ToolDescriptor(AIFunctionDeclaration declaration, Binder bind)
    {
        Declaration = declaration;
        _bind = bind;
    }

    public AIFunctionDeclaration Declaration { get; }
    internal bool DeferredOnly { get; private init; }

    /// <summary>Validate a complete JSON arguments object and execute once. Output conversion
    /// can fail after execution. Never retry automatically.</summary>
    public ValueTask<JsonElement> InvokeAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return Prepare(arguments)(context, cancellationToken);
    }

    internal PreparedCall Prepare(string arguments)
    {
        if (arguments.Length > MaxBytes || Encoding.UTF8.GetByteCount(arguments) > MaxBytes)
            throw new JsonException("Tool arguments exceed the byte limit.");
        return _bind(arguments);
    }

    internal static FrozenDictionary<string, ToolDescriptor> Register(IEnumerable<ITool> tools)
    {
        var registry = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            var name = tool.Name;
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Description);
            if (name.Length > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
                throw new ArgumentException("Invalid tool name.", nameof(tools));
            if (registry.ContainsKey(name))
                throw new ArgumentException($"Duplicate tool name '{name}'.", nameof(tools));

            var contracts = tool.GetType().GetInterfaces()
                .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ITool<,>))
                .ToArray();
            if (contracts.Length != 1 ||
                !contracts[0].GenericTypeArguments.SequenceEqual([tool.InputType, tool.OutputType]))
                throw new ArgumentException("A tool must implement one matching typed contract.", nameof(tools));

            var bind = typeof(ToolDescriptor).GetMethod(nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(contracts[0].GenericTypeArguments)
                .CreateDelegate<Func<ITool, string, ToolDescriptor>>();
            registry.Add(name, bind(tool, name));
        }
        return registry.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static ToolDescriptor Bind<TInput, TOutput>(ITool instance, string name)
    {
        Json.MakeReadOnly();
        var tool = (ITool<TInput, TOutput>)instance;
        var input = (JsonTypeInfo<TInput>)Json.GetTypeInfo(typeof(TInput));
        var output = (JsonTypeInfo<TOutput>)Json.GetTypeInfo(typeof(TOutput));
        var contract = ToolSchema.Create(input);
        ToolSchema.CheckOutput(output);
        var declaration = new Function(name, tool.Description, contract.Schema);
        return new ToolDescriptor(declaration, PrepareCall) { DeferredOnly = instance is IDeferredTool };

        PreparedCall PrepareCall(string arguments)
        {
            var root = JsonElement.Parse(arguments, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = Json.MaxDepth
            });
            var value = contract.Read(root).Deserialize(input);
            if (value != null)
                contract.ValidateBound?.Invoke(value);
            return (context, token, dispatch) => ExecuteAsync(value!, context, token, dispatch);
        }

        async ValueTask<JsonElement> ExecuteAsync(TInput value, ToolContext context, CancellationToken token, TaskCompletionSource<bool>? dispatch)
        {
            token.ThrowIfCancellationRequested();
            dispatch?.SetResult(true);
            var result = await tool.ExecuteAsync(value!, context, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var buffer = new ResultBuffer(token);
            using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = Json.MaxDepth });
            JsonSerializer.Serialize(writer, result, output);
            writer.Flush();
            return JsonElement.Parse(buffer.Written);
        }
    }

    internal static JsonElement SnapshotArguments(IDictionary<string, object?> arguments, CancellationToken token)
    {
        var buffer = new ResultBuffer(token);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = Json.MaxDepth });
        JsonSerializer.Serialize(writer, arguments, ArgumentJson);
        writer.Flush();
        return JsonElement.Parse(buffer.Written, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = Json.MaxDepth
        });
    }

    // Utf8JsonWriter replaces unpaired surrogates with U+FFFD. Validate the exact
    // strings being written, without enumerating model objects or getters twice.
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private sealed class ArgumentValueConverter : JsonConverter<object>
    {
        public override bool CanConvert(Type type) => type == typeof(char) || typeof(JsonNode).IsAssignableFrom(type);

        public override object Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            // JsonNode.WriteTo bypasses the options' string converter for primitive values.
            if (value is JsonObject obj)
                JsonSerializer.Serialize<IDictionary<string, JsonNode?>>(writer, obj, options);
            else if (value is JsonArray array)
                JsonSerializer.Serialize<IList<JsonNode?>>(writer, array, options);
            else if (value is JsonValue scalar)
                JsonSerializer.Serialize(writer, scalar.GetValue<object>(), options);
            else
                JsonSerializer.Serialize(writer, ((char)value).ToString(), options);
        }

        public override void WriteAsPropertyName(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            var key = ((char)value).ToString();
            StrictUtf8.GetByteCount(key);
            writer.WritePropertyName(key);
        }
    }

    // Reject oversized individual strings before the writer allocates escaping scratch space.
    private sealed class ToolStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value.Length > MaxBytes - 2)
                throw new JsonException("Tool result exceeds the byte limit.");
            if (options == ArgumentJson)
                StrictUtf8.GetByteCount(value);
            writer.WriteStringValue(value);
        }

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            StrictUtf8.GetByteCount(value);
            writer.WritePropertyName(value);
        }
    }

    private sealed class ResultBuffer(CancellationToken token) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _bytes = new();
        public ReadOnlySpan<byte> Written => _bytes.WrittenSpan;

        public void Advance(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count > MaxBytes - _bytes.WrittenCount)
                throw new JsonException("Tool result exceeds the byte limit.");
            _bytes.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            token.ThrowIfCancellationRequested();
            // Utf8JsonWriter reserves worst-case space for a token, including up to
            // six bytes per escaped character. Bound reservations separately from
            // actual bytes so a valid 64 KiB ASCII string still fits.
            if (sizeHint > 6 * MaxBytes + 4096)
                throw new JsonException("Tool result exceeds the byte limit.");
            var size = Math.Max(1, sizeHint);
            return _bytes.GetMemory(size)[..size];
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }
}
