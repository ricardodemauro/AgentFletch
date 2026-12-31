# AgentFletch local candidate

Read LICENSE-SCOPE.txt in the package. MITNC-1.1 (source-available) covers authorized new material only. Existing Apache-2.0 rights and upstream terms continue.

For .NET 10 use AgentFletch with an application-owned Microsoft.Extensions.AI.IChatClient.
Keep automatic tool invocation disabled. Add AgentFletch.Storage.Sqlite for private local
persistence or AgentFletch.Protocol for the Pi v1.11.0 text subset. The optional
AgentFletch.Workers library supports app-controlled, in-memory detached tasks.
All three adapters depend on core.

```csharp
using AgentFletch;

var agent = new AgentDefinition("demo", "Answer briefly.", chatClient);
var runner = new AgentRunner(new InMemoryAgentStore());
var thread = await runner.CreateThreadAsync(agent.Id, token);
var result = await runner.RunAsync(agent, thread.Id, "Hello", token);
Console.WriteLine(result.Run.Status);
```

Supply chatClient and a cancellation token. Inspect terminal status before using
the answer. Cancellation cannot reverse tool effects. Keep secrets out of history.
See the [repository](https://github.com/ricardodemauro/AgentFletch) for runnable
examples, storage recovery and transport limits. For local validation only.
