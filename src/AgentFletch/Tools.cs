namespace AgentFletch;

/// <summary>Registration metadata must remain stable for the lifetime of the tool.</summary>
public interface ITool
{
    string Name { get; }
    string Description { get; }
    Type InputType { get; }
    Type OutputType { get; }
}

public interface ITool<TInput, TOutput> : ITool
{
    Type ITool.InputType => typeof(TInput);
    Type ITool.OutputType => typeof(TOutput);

    ValueTask<TOutput> ExecuteAsync(TInput input, ToolContext context, CancellationToken cancellationToken);
}

public sealed record ToolContext(Guid ThreadId, Guid RunId, string CallId);
