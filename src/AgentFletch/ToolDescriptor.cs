using System.Collections.Frozen;
using System.Reflection;
using System.Text;
using System.Text.Json;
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
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private sealed class Function(string name, string description, JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;
    }

    private delegate ValueTask<JsonElement> Invoke(string arguments, ToolContext context, CancellationToken token);
    private readonly Invoke _invoke;

    private ToolDescriptor(AIFunctionDeclaration declaration, Invoke invoke)
    {
        Declaration = declaration;
        _invoke = invoke;
    }

    public AIFunctionDeclaration Declaration { get; }

    /// <summary>Validate a complete JSON arguments object and execute once. Output conversion
    /// can fail after execution. Never retry automatically.</summary>
    public ValueTask<JsonElement> InvokeAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (arguments.Length > MaxBytes || Encoding.UTF8.GetByteCount(arguments) > MaxBytes)
            throw new JsonException("Tool arguments exceed the byte limit.");
        return _invoke(arguments, context, cancellationToken);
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
        return new ToolDescriptor(declaration, ExecuteAsync);

        async ValueTask<JsonElement> ExecuteAsync(string arguments, ToolContext context, CancellationToken token)
        {
            var root = JsonElement.Parse(arguments, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = Json.MaxDepth
            });
            var value = contract.Read(root).Deserialize(input);
            token.ThrowIfCancellationRequested();
            var result = await tool.ExecuteAsync(value!, context, token).ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, output);
            if (bytes.Length > MaxBytes)
                throw new JsonException("Tool result exceeds the byte limit.");
            return JsonElement.Parse(bytes);
        }
    }
}
