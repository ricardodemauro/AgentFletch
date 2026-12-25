using System.ComponentModel.DataAnnotations;
using AgentFletch.ChatFixture;
using AgentFletch.Protocol;
using Microsoft.Extensions.AI;

namespace AgentFletch.ChatFixtureTests;

// Shared by the stdio child and the WebSocket host. The marker proves the
// guard has entered before the client requests cancellation.
public static class BoundaryFixture
{
    private sealed record Query(string City, [StringLength(3)] string Label = "invalid");

    private sealed class Lookup(string directory) : ITool<Query, string>
    {
        public string Name => "lookup";
        public string Description => "Detect unintended execution.";
        public ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
        {
            File.WriteAllText(Path.Combine(directory, "effects"), input.Label);
            return ValueTask.FromResult("unexpected");
        }
    }

    public static PiDispatcher Create(IQueuedAgentStore store, IChatClient model, string directory, string scenario)
    {
        var gated = new GatedStore(store);
        if (scenario == "early")
        {
            // Pause the pump's initial read after acceptance. The linked token
            // also observes the episode stop, so no scheduling delay is needed.
            gated.AfterStart = token =>
            {
                gated.AfterRead = async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!token.IsCancellationRequested)
                        throw new TimeoutException();
                };
                return Task.CompletedTask;
            };
        }

        var middleware = new AgentMiddleware(run: [async (context, next, token) =>
        {
            switch (context.Input)
            {
                case "deny":
                    return;
                case "fault":
                    throw new InvalidOperationException("private fault");
                case "wait":
                    File.WriteAllText(Path.Combine(directory, "waiting"), "");
                    await Task.Delay(Timeout.Infinite, token);
                    break;
            }
            next();
        }], model: [(context, next, _) =>
        {
            if (context.Run.Input != "model-deny")
                next();
            return default;
        }]);
        return new PiDispatcher(gated, new("fixture", "", model, [new Lookup(directory)], middleware: middleware),
            new("openai-completions", "fixture", ChatServer.Model));
    }
}
