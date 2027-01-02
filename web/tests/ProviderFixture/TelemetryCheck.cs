using System.Diagnostics;
using System.Net;
using AgentFletch;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;
using OpenTelemetry;
using OpenTelemetry.Metrics;

internal static class TelemetryCheck
{
    internal static async Task Verify()
    {
        await CheckTransport();
        var spans = new Capture();
        var counts = new Totals();
        var reader = new BaseExportingMetricReader(counts);
        using var sdk = new LocalTelemetry(spans, reader);
        await CheckTransport();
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

    private static async Task CheckTransport()
    {
        using var inventory = (SocketsHttpHandler)ProviderClient.Transport(true);
        if (inventory.ActivityHeadersPropagator != null) throw new InvalidDataException("Loopback propagation enabled.");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var receiver = builder.Build();
        // Check names on the wire without recording header values or request bodies.
        receiver.Run(context =>
        {
            string[] forbidden = ["traceparent", "tracestate", "baggage", "Request-Id", "Correlation-Context",
                "Request-Context", "X-Correlation-ID", "X-Request-ID", "b3", "X-B3-TraceId", "X-B3-SpanId"];
            if (forbidden.Any(context.Request.Headers.ContainsKey))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return Task.CompletedTask;
            }
            context.Response.ContentType = "text/event-stream";
            return context.Response.WriteAsync("""
                data: {"id":"sample","model":"sample","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}

                data: [DONE]

                """ + "\n");
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await receiver.StartAsync(timeout.Token);
        var endpoint = new Uri(receiver.Urls.Single());
        foreach (var format in new[] { ActivityIdFormat.W3C, ActivityIdFormat.Hierarchical })
        {
            using var activity = new Activity("synthetic").SetIdFormat(format).AddBaggage("sample", "test");
            activity.TraceStateString = "sample=test";
            activity.Start();
            using var slots = new SemaphoreSlim(1);
            using var client = new ProviderClient(new("test", "Ollama", "sample", "Test", true),
                "synthetic-key", slots, () => new LocalReceiver(endpoint));
            var reply = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "sample")], cancellationToken: timeout.Token);
            if (reply.Text != "ok" || Activity.Current != activity) throw new InvalidDataException();
        }
        await receiver.StopAsync(timeout.Token);
    }

    // Substitute just the destination before the real handler sends the synthetic request.
    private sealed class LocalReceiver(Uri endpoint) : DelegatingHandler(ProviderClient.Transport())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.RequestUri = endpoint;
            var handler = (SocketsHttpHandler)InnerHandler!;
            var dial = handler.ConnectCallback!;
            handler.ConnectCallback = (context, cancellation) =>
                context.DnsEndPoint.Host == endpoint.Host && context.DnsEndPoint.Port == endpoint.Port
                    ? dial(context, cancellation) : throw new InvalidOperationException("Unexpected destination.");
            return base.SendAsync(request, token);
        }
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
