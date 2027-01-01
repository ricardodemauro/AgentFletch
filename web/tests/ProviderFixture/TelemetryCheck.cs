using System.Diagnostics;
using AgentFletch;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;
using OpenTelemetry;
using OpenTelemetry.Metrics;

internal static class TelemetryCheck
{
    internal static async Task Verify()
    {
        var spans = new Capture();
        var counts = new Totals();
        var reader = new BaseExportingMetricReader(counts);
        using var sdk = new LocalTelemetry(spans, reader);
        using var operations = new OperationalLog(sdk.Enabled);
        using var ambient = new Activity("private-transport").AddBaggage("private", "private").Start();
        using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
            [new TextContent("private-answer"), new UsageContent(new() { InputTokenCount = 17, OutputTokenCount = 3 })])
            { FinishReason = ChatFinishReason.Stop }]));
        var agent = new AgentDefinition("private-agent", "private-prompt", model,
            middleware: new() { ContextBudget = new(4096, 512), Telemetry = operations.Local });
        var runner = new AgentRunner(new InMemoryAgentStore());
        var thread = await runner.CreateThreadAsync(agent.Id);
        var result = await runner.RunAsync(agent, thread.Id, "private-input");
        if (!reader.Collect(5000) || !sdk.Enabled || !ReferenceEquals(Activity.Current, ambient) ||
            spans.Items is not [{ OperationName: "agentfletch.model" } child, { OperationName: "agentfletch.run" } root] ||
            root.ParentId != null || root.TraceId == ambient.TraceId || child.ParentSpanId != root.SpanId ||
            root.GetTagItem("run.id") as string != result.Run.Id.ToString() ||
            spans.Items.Any(s => s.Baggage.Any() || s.TagObjects.Any(t => t.ToString().Contains("private"))) ||
            counts.Values["agentfletch.runs"] != 1 || counts.Values["agentfletch.model.attempts"] != 1 ||
            counts.Values["agentfletch.model.estimated_input"] <= 0 ||
            counts.Values["agentfletch.model.tokens.input"] != 17 || counts.Values["agentfletch.model.tokens.output"] != 3)
            throw new InvalidDataException("Local telemetry check failed.");
    }

    private sealed class Capture : BaseProcessor<Activity>
    {
        internal List<Activity> Items { get; } = [];
        public override void OnEnd(Activity data) => Items.Add(data);
    }

    private sealed class Totals : BaseExporter<Metric>
    {
        internal Dictionary<string, long> Values { get; } = [];
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.MetricType != MetricType.LongSum) continue;
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var key = metric.Name;
                    foreach (var tag in point.Tags)
                        if (tag.Key == "direction") key += "." + tag.Value;
                    Values[key] = point.GetSumLong();
                }
            }
            return ExportResult.Success;
        }
    }
}
