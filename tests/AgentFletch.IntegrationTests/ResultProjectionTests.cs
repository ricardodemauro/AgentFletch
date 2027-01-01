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
}
