using System.Collections.Immutable;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public class ConsumerTests
{
    [Fact]
    public async Task ConstructsAgentRunnerAndTypedToolWithoutContainer()
    {
        var token = TestContext.Current.CancellationToken;
        using var model = new ScriptedChatClient(new ChatScript([
            new(ChatRole.Assistant, "three") { FinishReason = ChatFinishReason.Stop }
        ]));
        var tools = new List<ITool> { new LengthTool() };
        var agent = new AgentDefinition("sample", "Count letters.", model, tools, new RunLimits(2, 1));
        tools.Clear();
        var tool = Assert.IsAssignableFrom<ITool<string, int>>(Assert.Single(agent.Tools));
        Assert.Equal(typeof(string), tool.InputType);
        Assert.Equal(typeof(int), tool.OutputType);
        var runner = new AgentRunner(new InMemoryAgentStore());
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var run = new Run(Guid.NewGuid(), thread.Id, "abc", RunStatus.Created);
        var other = new Run(Guid.NewGuid(), thread.Id, "def", RunStatus.Created);
        var completed = run with { Status = RunStatus.Completed, ToolCalls = 1 };
        var terminal = new RunEnded(new RunResult(completed, []));
        Assert.Equal(run.Id, terminal.RunId);
        Assert.Equal(0, other.ToolCalls);
        Assert.Equal(0, run.ToolCalls);
        Assert.Equal(1, agent.Limits.MaxToolCalls);
        Assert.Equal(3, await tool.ExecuteAsync(run.Input, new ToolContext(thread.Id, run.Id, "1"), token));
        var result = await runner.RunAsync(agent, thread.Id, run.Input, token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(0, result.Run.ToolCalls);
        Assert.Equal("three", Assert.IsType<TextBlock>(Assert.Single(Assert.Single(result.Messages).Content)).Text);
        Assert.True(Assert.Single(model.Requests).Streaming);
    }

    [Fact]
    public async Task PreCancelledRunnerDoesNotTouchStoreOrModel()
    {
        using var model = new ScriptedChatClient();
        var agent = new AgentDefinition("sample", "instructions", model);
        var runner = new AgentRunner(new CreationOnlyStore());
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.CreateThreadAsync(agent.Id, cancelled).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(agent, Guid.NewGuid(), "input", cancelled));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task QueueValidatesAgentThenCapabilityAndDefersReadingUntilEnumeration()
    {
        var token = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        using var model = new ScriptedChatClient();
        var agent = new AgentDefinition("sample", "", model);
        var runner = new AgentRunner(new CreationOnlyStore());
        Assert.Throws<ArgumentNullException>("agent", () => runner.DrainAsync(null!, id, token));
        await Assert.ThrowsAsync<ArgumentNullException>("agent", () =>
            runner.EnqueueAsync(null!, id, QueuedInputKind.Steering, "ask", cancellationToken: token).AsTask());
        Assert.Throws<NotSupportedException>(() => runner.DrainAsync(agent, id, token));
        var drain = new AgentRunner(new InMemoryAgentStore()).DrainAsync(agent, id, token);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => drain.ToListAsync(token).AsTask());
        Assert.Empty(model.Requests);
    }

    [Fact]
    public void RejectsDuplicateAndAmbiguousRegistrations()
    {
        using var model = new ScriptedChatClient();
        Assert.Throws<ArgumentException>(() => new AgentDefinition("id", "", model, [new LengthTool(), new LengthTool()]));
        Assert.Throws<ArgumentException>(() => new AgentDefinition("id", "", model, [new AmbiguousTool()]));
    }

    [Fact]
    public void RejectsInvalidLimitsButAllowsDisablingTools()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(maxModelCalls: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(maxToolCalls: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(maxInputChars: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(maxResponseChars: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(timeout: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLimits(timeout: TimeSpan.MaxValue));
        Assert.Equal(0, new RunLimits(maxToolCalls: 0).MaxToolCalls);
    }

    private class LengthTool : ITool<string, int>
    {
        public string Name => "length";
        public string Description => "Return the length of a string.";

        public ValueTask<int> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(input.Length);
        }
    }

    private sealed class AmbiguousTool : LengthTool, ITool<int, int>
    {
        public Type InputType => typeof(int);
        public Type OutputType => typeof(int);
        public ValueTask<int> ExecuteAsync(int input, ToolContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CreationOnlyStore : IAgentStore
    {
        public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentThread(Guid.NewGuid(), agentId, 0, null));

        public ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long expectedRevision,
            string callId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
            ImmutableArray<AgentMessage> messages, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
