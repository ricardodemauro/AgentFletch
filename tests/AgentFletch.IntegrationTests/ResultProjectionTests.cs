using System.Text;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class ResultProjectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Document : ITool<string, string>
    {
        public string Name => "document";
        public string Description => "Read the synthetic text.";
        public string Text { get; } = string.Concat(Enumerable.Repeat("雪😀\\\"<\n", 200)) + "end-marker";
        public ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Text);
    }

    private static ChatScript Call() => new([new ChatResponseUpdate(ChatRole.Assistant,
        [new FunctionCallContent("repeat", "document", new Dictionary<string, object?> { ["input"] = "notes" })])
        { FinishReason = ChatFinishReason.ToolCalls }]);
    private static ChatScript Done() => new([new(ChatRole.Assistant, "done") { FinishReason = ChatFinishReason.Stop }]);

    [Fact]
    public async Task EscapedPreviewFitsContextAndOnlyTheAuthorizedReceiptRestoresEvidence()
    {
        using var model = new ScriptedChatClient(Call(), Done(), Call(), Done());
        var document = new Document();
        var limit = new ToolResultLimitMiddleware(192, ["document"]);
        var agent = new AgentDefinition("reader", "", model, [document], new(maxContextBytes: 2048),
            middleware: new() { ToolResultLimit = limit });
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var events = await runner.StreamAsync(agent, thread.Id, "read", Token).ToListAsync(Token);
        var first = Assert.IsType<RunEnded>(events[^1]).Result.Run;
        Assert.Equal(RunStatus.Completed, first.Status);
        var original = JsonSerializer.Serialize(document.Text);
        Assert.Equal(original, Assert.Single(events.OfType<ToolEnded>()).Result);
        var reopened = await SqliteAgentStore.OpenAsync(_root.FullName, Token);
        var second = await new AgentRunner(reopened).RunAsync(agent, thread.Id, "read again", Token);
        Assert.Equal(RunStatus.Completed, second.Run.Status);
        var results = model.Requests[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
        Assert.Equal(2, results.Length);
        string Locator(FunctionResultContent item)
        {
            Assert.Equal("repeat", item.CallId);
            var text = Assert.IsType<string>(item.Result);
            Assert.True(Encoding.UTF8.GetByteCount(text) <= 192);
            var view = JsonElement.Parse(text);
            Assert.True(view.GetProperty("truncated").GetBoolean());
            var preview = view.GetProperty("preview").GetString();
            Assert.False(string.IsNullOrEmpty(preview));
            Assert.StartsWith(preview, document.Text);
            return view.GetProperty("reference").GetString()!;
        }
        var reference = Locator(results[0]);
        Assert.NotEqual(reference, Locator(results[1]));
        var key = new ToolContext(thread.Id, first.Id, "repeat");
        int checks = 0;
        Assert.Null(await limit.ReadAsync(reopened, key, reference, _ => ++checks == 1, Token));
        Assert.Equal(2, checks);
        Assert.Null(await limit.ReadAsync(reopened, key with { RunId = second.Run.Id }, reference, _ => true, Token));
        Assert.Null(await limit.ReadAsync(reopened, key with { ThreadId = Guid.NewGuid() }, reference, _ => false, Token));
        Assert.Equal(original, await limit.ReadAsync(reopened, key, reference, c => c == key, Token));
        var saved = await reopened.ReadAsync(thread.Id, Token);
        Assert.All(saved.Invocations, i => Assert.Equal(original, i.Result!.Text));
    }

    [Fact]
    public async Task OnlyOlderCompletedPairsAreClearedAndTheTriggerIsRecomputedOnReopen()
    {
        using var model = new ScriptedChatClient(Call(), Done(), Call(), Done(), Call(), Done(), Done());
        var document = new Document();
        AgentDefinition Policy(int threshold) => new("reader", "", model, [document],
            middleware: new() { ClearOldToolResults = new(threshold, 1, ["document"]) });
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        var agent = Policy(1);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        for (int i = 0; i < 3; i++)
            Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, thread.Id, $"read {i}", Token)).Run.Status);
        var original = JsonSerializer.Serialize(document.Text);
        string[] Results()
        {
            var contents = model.Requests[^1].Messages.SelectMany(m => m.Contents).ToArray();
            var results = contents.OfType<FunctionResultContent>().ToArray();
            Assert.Equal(contents.OfType<FunctionCallContent>().Select(c => c.CallId), results.Select(r => r.CallId));
            return results.Select(r => Assert.IsType<string>(r.Result)).ToArray();
        }
        Assert.Equal(["{\"olderResultOmitted\":true}", original, original], Results());
        var reopened = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        var restored = await reopened.RunAsync(Policy(int.MaxValue), thread.Id, "review", Token);
        Assert.Equal(RunStatus.Completed, restored.Run.Status);
        Assert.Equal([original, original, original], Results());
    }

    [Fact]
    public async Task SummariesPreserveTheUserAndSourceLinesAndFallBackOnInvalidSelection()
    {
        var reply = "Decision: hold.\nFact: tests pass.\nPending: verify.\nUncertain: offline.\n" + new string('x', 400);
        ChatScript Report() => new([new(ChatRole.Assistant, reply) { FinishReason = ChatFinishReason.Stop }]);
        using var model = new ScriptedChatClient(Report(), Report(), Done(), Done());
        var store = await SqliteAgentStore.OpenAsync(_root.FullName, Token);
        var runner = new AgentRunner(store);
        AgentDefinition Policy(bool invalid) => new("reader", "", model, middleware: new()
        {
            ConversationSummary = new(1, 192, lines => invalid ? [0, lines.Length] : [0, 1, 2, 3])
        });
        var agent = Policy(false);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        const string user = "Do not publish.\nReport findings only.";
        foreach (var input in new[] { user, "repeat", "review" })
            Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, thread.Id, input, Token)).Run.Status);
        var projected = model.Requests[^1].Messages;
        Assert.Equal(user, projected[1].Text);
        Assert.Equal(ChatRole.Assistant, projected[2].Role);
        Assert.Contains("message 1", projected[2].Text);
        foreach (var line in reply.Split('\n').Take(4)) Assert.Contains(line, projected[2].Text);
        Assert.DoesNotContain("xxx", projected[2].Text);
        Assert.Equal(reply, projected[4].Text);
        var reopened = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        await reopened.RunAsync(Policy(true), thread.Id, "review", Token);
        Assert.Equal(reply, model.Requests[^1].Messages[2].Text);
    }

    [Fact]
    public async Task FinalBudgetIncludesProjectedToolPairDeclarationsIdentityAndResponseReserve()
    {
        using var model = new ScriptedChatClient(Call(), Done(), Call(), Done(), Call());
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        AgentDefinition Agent(int window) => new("reader", "Report", model, [new Document()], middleware: new()
        {
            ToolResultLimit = new(192, ["document"]),
            ContextBudget = new(window, 512, 1)
        });
        async Task<Run> Execute(AgentDefinition agent)
        {
            var thread = await runner.CreateThreadAsync(agent.Id, Token);
            return (await runner.RunAsync(agent, thread.Id, "read", Token)).Run;
        }
        var baseline = Agent(100_000);
        Assert.Equal(RunStatus.Completed, (await Execute(baseline)).Status);
        var request = model.Requests[^1].Messages;
        var policy = baseline.Middleware.ContextBudget!;
        var estimate = policy.EstimateInputTokens(baseline, request);
        Assert.True(estimate > policy.EstimateInputTokens(new("reader", "Report", model), request));
        Assert.True(estimate > policy.EstimateInputTokens(baseline, request.Skip(1)));
        int boundary = checked((int)estimate + policy.ResponseReserve);
        Assert.Equal(RunStatus.Completed, (await Execute(Agent(boundary))).Status);
        var failed = await Execute(Agent(boundary - 1));
        Assert.Equal(RunFailure.ContextLimit, failed.Failure);
        Assert.Equal(1, failed.ModelCalls);
        Assert.Equal(5, model.Requests.Length);
    }
}
