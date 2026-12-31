namespace AgentFletch;

/// <summary>Registration metadata must remain stable for the lifetime of the tool.</summary>
public interface ITool
{
    string Name { get; }
    string Description { get; }
    Type InputType { get; }
    Type OutputType { get; }
}

/// <summary>Never advertise or dispatch this operation by direct model name.</summary>
public interface IDeferredTool : ITool { }

/// <summary>Register a concrete instance in AgentDefinition.tools. The caller owns
/// its lifetime and concurrency. Wrap an existing service or factory in a tool to
/// create and dispose call-scoped dependencies inside ExecuteAsync.</summary>
/// <remarks>
/// Use 1–64 ASCII letters, digits, underscores or hyphens for a case-sensitive name.
/// Pass only descriptor.Declaration in ChatOptions.Tools without automatic invocation.
/// Arguments are a complete object, with a required "input" key for scalars and lists.
/// Both JSON documents are limited to 64 KiB and 32 levels. Use plain acyclic DTOs,
/// strings, booleans, standard numeric types, Guid, DateTime, DateTimeOffset, arrays
/// or List&lt;T&gt;. Byte arrays, enums and custom converters are unsupported.
/// Names default to camel case. Non-optional constructor parameters, non-nullable
/// properties, required members and [Required] must be present. Optional constructor
/// defaults apply on omission. Use nullable properties for optional reference values.
/// Supported validation annotations are Required, numeric Range and StringLength.
/// </remarks>
public interface ITool<TInput, TOutput> : ITool
{
    Type ITool.InputType => typeof(TInput);
    Type ITool.OutputType => typeof(TOutput);

    ValueTask<TOutput> ExecuteAsync(TInput input, ToolContext context, CancellationToken cancellationToken);
}

public sealed record ToolContext(Guid ThreadId, Guid RunId, string CallId);
