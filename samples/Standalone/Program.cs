using AgentFletch;

using var model = new EchoClient();
var agent = new AgentDefinition("demo", "", model);
var runner = new AgentRunner(new InMemoryAgentStore());
var thread = await runner.CreateThreadAsync(agent.Id);
var result = await runner.RunAsync(agent, thread.Id, "Hello from C#");
if (result.Run.Status != RunStatus.Completed || result.Run.ModelCalls != 1 ||
    result.Messages[^1].Content.Single() is not TextBlock { Text: "Hello from C#" } answer)
    throw new InvalidOperationException("Unexpected echo result.");
Console.WriteLine(answer.Text);
