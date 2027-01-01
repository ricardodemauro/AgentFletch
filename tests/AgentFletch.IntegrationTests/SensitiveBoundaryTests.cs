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
        List<RunMeasurement> observed = [];
        var agent = new AgentDefinition("reader", "", model, middleware: new() { SensitiveData = Guard, Telemetry = new(observed.Add) });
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
        Assert.Empty(observed[0].Attempts);
        Assert.Equal(RunFailure.Rejected, observed[1].Failure);
        Assert.Equal([MiddlewareOutcome.Failed, MiddlewareOutcome.Failed, MiddlewareOutcome.Succeeded],
            observed.SelectMany(run => run.Attempts).Select(model => model.Outcome));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(observed));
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
        int scans = 0;
        var agent = new AgentDefinition("reader", "", model, [lookup], middleware: new(tool: [Rewrite])
        {
            SensitiveData = new(s =>
        {
            if (s.Length > 500 && s.Contains("private-marker", StringComparison.Ordinal) && scans++ == 0)
                throw new InvalidOperationException();
            return s == "private-marker";
        }),
            ToolResultLimit = new(192, ["lookup"])
        });
        var store = await SqliteAgentStore.OpenAsync(_root.FullName, Token);
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "check", Token);
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Equal(2, model.Requests.Length);
        Assert.Equal(1, lookup.Calls);
        Assert.Equal(1, scans);
        var state = await store.ReadAsync(thread.Id, Token);
        Assert.Equal(InvocationStatus.Rejected, state.Invocations.Single(i => i.Call.CallId == "rewrite").Status);
        Assert.Contains("private-marker", state.Invocations.Single(i => i.Call.CallId == "lookup").Result!.Text);
    }

    [Fact]
    public async Task CancellingDuringBufferedDeliveryDoesNotDispatchOrSettleProvisionalContent()
    {
        var lookup = new Lookup();
        using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
            [new TextContent("first"), Request("a").Contents.Single(), new TextContent("second"),
                Request("b").Contents.Single(), new TextContent("third"), Request("c").Contents.Single(),
                new TextContent("fourth")]) { FinishReason = ChatFinishReason.ToolCalls }]));
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        List<RunMeasurement> records = [];
        var agent = new AgentDefinition("reader", "", model, [lookup], middleware: new()
        { SensitiveData = Guard, Telemetry = new(records.Add) });
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        List<AgentEvent> events = [];
        await foreach (var item in runner.StreamAsync(agent, thread.Id, "check", cancel.Token))
        {
            events.Add(item);
            if (item is TextDelta) await cancel.CancelAsync();
        }
        var run = Assert.IsType<RunEnded>(events[^1]).Result.Run;
        Assert.Equal(RunStatus.Cancelled, run.Status);
        Assert.Equal(RunStatus.Cancelled, Assert.Single(records).Status);
        Assert.Null(Assert.Single(records[0].Attempts).ReportedUsage);
        Assert.Equal(0, run.ToolCalls);
        Assert.Equal(0, lookup.Calls);
        Assert.DoesNotContain(events.OfType<TextDelta>(), d => d.Text == "fourth");
    }

    [Fact]
    public async Task TelemetryKeepsReportedUsageSeparateAndSinkFailureCannotOverrideSettlement()
    {
        using var model = new ScriptedChatClient(new ChatScript([Request("private-id")]),
            new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("private-answer"),
                new UsageContent(new() { InputTokenCount = 17, OutputTokenCount = 3, TotalTokenCount = 20 })])
                { FinishReason = ChatFinishReason.Stop }]));
        List<RunMeasurement> records = [];
        var agent = new AgentDefinition("reader", "private-prompt", model, [new Lookup()], middleware: new()
        {
            ContextBudget = new(4096, 512),
            Telemetry = new(record =>
            {
                records.Add(record);
                throw new IOException("private-sink-error");
            })
        });
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(_root.FullName, Token));
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "private-request", Token);
        var record = Assert.Single(records);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(thread.Id, record.ThreadId);
        Assert.Equal(result.Run.Id, record.RunId);
        Assert.Equal(1, record.ToolCalls);
        Assert.Equal(2, record.ModelCalls);
        Assert.Null(record.Attempts[0].ReportedUsage);
        Assert.Equal(new TokenUsage(17, 3, 20), record.Attempts[1].ReportedUsage);
        Assert.True(record.Attempts[1].EstimatedInputTokens > record.Attempts[0].EstimatedInputTokens);
        Assert.All(record.Attempts, a => Assert.InRange(a.Elapsed, TimeSpan.Zero, record.Elapsed));
        // Without diagnostics, existing value comparisons must not depend on hidden span offsets.
        Assert.All(record.Attempts, a => Assert.Equal(new ModelMeasurement(a.Number, a.Elapsed,
            a.EstimatedInputTokens, a.ReportedUsage, a.Outcome), a));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(record));
    }
}
