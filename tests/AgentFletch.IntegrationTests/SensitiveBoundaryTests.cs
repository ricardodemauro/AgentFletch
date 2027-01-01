using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class SensitiveBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly SensitiveDataMiddleware Guard = new(s => s.Contains("private-marker", StringComparison.Ordinal));

    private sealed class Lookup : ITool<string, string>
    {
        public string Name => "lookup";
        public string Description => "Synthetic lookup";
        public int Calls { get; private set; }
        public ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new string('x', 500) + "private-marker");
        }
    }

    private static ChatResponseUpdate Request(string id) => new(ChatRole.Assistant,
        [new FunctionCallContent(id, "lookup", new Dictionary<string, object?> { ["input"] = "ok" })])
    { FinishReason = ChatFinishReason.ToolCalls };

    [Fact]
    public async Task BufferedResponseAndMalformedCallsCannotExposeFragmentsOrIdentifiers()
    {
        using var model = new ScriptedChatClient(
            new([new(ChatRole.Assistant, "private-"), new(ChatRole.Assistant, "marker") { FinishReason = ChatFinishReason.Stop }]),
            new([Request("private-marker")], Fault: new IOException("private-marker")),
            new([new(ChatRole.Assistant, "private-"), new(ChatRole.Assistant, "document") { FinishReason = ChatFinishReason.Stop }]));
        var agent = new AgentDefinition("reader", "", model, middleware: new() { SensitiveData = Guard });
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        async Task<List<AgentEvent>> Read(string input)
        {
            var thread = await runner.CreateThreadAsync(agent.Id, Token);
            return await runner.StreamAsync(agent, thread.Id, input, Token).ToListAsync(Token);
        }
        foreach (var input in new[] { "private-marker", "split", "broken" })
        {
            var events = await Read(input);
            Assert.Empty(events.OfType<TextDelta>());
            Assert.Empty(events.OfType<ToolRejected>());
            var result = Assert.IsType<RunEnded>(events[^1]).Result;
            Assert.Equal(RunStatus.Failed, result.Run.Status);
            Assert.Empty(result.Rejections);
        }
        var clean = await Read("safe");
        Assert.Equal("private-document", Assert.Single(clean.OfType<TextDelta>()).Text);
        Assert.Equal(3, model.Requests.Length);
    }

    [Fact]
    public async Task DeniesRewrittenInputAndPreventsAPartialResultFromBypassingInspection()
    {
        var lookup = new Lookup();
        ValueTask Rewrite(ToolCallContext context, ToolNext next, CancellationToken token)
        {
            if (context.Call.CallId == "rewrite") next(JsonElement.Parse("""{"input":"private\u002dmarker"}"""));
            else next();
            return ValueTask.CompletedTask;
        }
        using var model = new ScriptedChatClient(new([Request("rewrite")]), new([Request("lookup")]));
        var agent = new AgentDefinition("reader", "", model, [lookup], middleware: new(tool: [Rewrite])
        { SensitiveData = Guard, ToolResultLimit = new(192, ["lookup"]) });
        var store = await SqliteAgentStore.OpenAsync(_root.FullName, Token);
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "check", Token);
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Equal(2, model.Requests.Length);
        Assert.Equal(1, lookup.Calls);
        var state = await store.ReadAsync(thread.Id, Token);
        Assert.Equal(InvocationStatus.Rejected, state.Invocations.Single(i => i.Call.CallId == "rewrite").Status);
        Assert.Contains("private-marker", state.Invocations.Single(i => i.Call.CallId == "lookup").Result!.Text);
    }
}
