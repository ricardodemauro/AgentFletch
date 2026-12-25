using Microsoft.Extensions.AI;

namespace AgentFletch;

internal sealed class ModelAttempt(AgentDefinition agent, CancellationToken stop)
{
    public MiddlewareScope Scope { get; } = new(stop);
    public IChatClient Client { get; private set; } = agent.Model;
    public ChatOptions? Options { get; private set; }
    public bool RetryOnce { get; private set; }

    public async ValueTask<bool> ConfigureAsync(RunContext[] inputs, int number)
    {
        float? temperature = null;
        foreach (var run in inputs)
        {
            // Each input gets the full policy. Only the latest input routes
            // the shared request, including when it selects default options.
            Client = agent.Model;
            RetryOnce = false;
            temperature = null;
            foreach (var layer in agent.Middleware.Model)
            {
                if (!await Scope.EnterAsync(next => layer(new(run, number, temperature),
                    (client, value, retry, after) => next(after, () =>
                    {
                        Client = client ?? Client;
                        temperature = value ?? temperature;
                        RetryOnce |= retry;
                    }), stop)))
                    return false;
                if (temperature is float t && (!float.IsFinite(t) || t < 0 || t > 2))
                    return false;
            }
        }
        if (temperature != null || agent.ToolRegistry.Count != 0)
            Options = new()
            {
                Temperature = temperature,
                Tools = agent.ToolRegistry.Count == 0 ? null :
                    [.. agent.ToolRegistry.Values.Select(tool => tool.Declaration)]
            };
        return true;
    }
}
