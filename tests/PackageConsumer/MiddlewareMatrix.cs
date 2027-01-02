using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using AgentFletch;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

// Same synthetic proposals on both paths. Measure runtime behavior, never model quality.
internal static class MiddlewareMatrix
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        foreach (var scenario in new[] { "correct", "stalled", "uncertain" })
        {
            for (int repetition = 1; repetition <= 2; repetition++)
            {
                var baseline = await Measure(scenario, repetition, false, token);
                var configured = await Measure(scenario, repetition, true, token);
                if (scenario == "correct" && configured >= baseline)
                    throw new InvalidDataException("Expected smaller model context.");
            }
        }
    }

    private static async Task<long> Measure(string scenario, int repetition, bool configured, CancellationToken token)
    {
        static ChatScript Call(string id, object input) => new([new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent(id, "lookup", new Dictionary<string, object?> { ["input"] = input })])
        { FinishReason = ChatFinishReason.ToolCalls }]);
        var done = new ChatScript([new(ChatRole.Assistant, "7") { FinishReason = ChatFinishReason.Stop }]);
        ChatScript[] scripts = scenario switch
        {
            "correct" => [Call("wrong", 7), Call("fixed", "note"), done],
            "stalled" => [Call("a", "note"), Call("b", "note"), Call("c", "note"), done],
            _ => [Call("lost", "note")]
        };
        using var model = new ScriptedChatClient(scripts);
        var lookup = new Lookup();
        RunMeasurement? measured = null;
        // Exercise the same package with signals disabled, captured and a failing local subscriber.
        var enabled = configured || repetition == 2;
        var broken = !configured && repetition == 2;
        List<Activity> spans = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "AgentFletch",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(listener);
        using var metrics = new MeterListener();
        Dictionary<string, long> sums = [];
        bool invalid = false;
        metrics.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "AgentFletch") meter.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            sums[instrument.Name] = sums.GetValueOrDefault(instrument.Name) + value;
            foreach (var tag in tags)
                invalid |= tag.Key != "outcome" || tag.Value is not ("Completed" or "Failed" or "Interrupted" or
                    "Succeeded" or "Rejected" or "Uncertain");
            if (broken) throw new IOException("local listener failure");
        });
        metrics.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            invalid |= value < 0 || instrument.Unit != "s";
            sums[instrument.Name] = sums.GetValueOrDefault(instrument.Name) + 1;
        });
        metrics.Start();
        var policy = new AgentMiddleware
        {
            ContextBudget = new(8192, 512),
            Telemetry = new(entry => measured = entry) { EnableDiagnostics = enabled },
            ToolResultLimit = configured ? new(192, ["lookup"]) : null,
            ToolErrors = configured ? new() : null,
            LoopDetection = configured ? new(2) : null
        };
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var agent = new AgentDefinition("reader", "Return the documented version.", model, [lookup], middleware: policy);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var result = await runner.RunAsync(agent, thread.Id, "Check note", token);
        var state = await store.ReadAsync(thread.Id, token);
        var trace = measured ?? throw new InvalidDataException("Missing measurement.");
        bool stalled = scenario == "stalled" && configured;
        var expected = scenario == "uncertain" ? RunStatus.Interrupted : stalled ? RunStatus.Failed : RunStatus.Completed;
        int calls = scenario == "stalled" ? (configured ? 2 : 3) : 1;
        if (trace.Status != expected || trace.RunId != result.Run.Id || trace.ModelCalls != scripts.Length - (stalled ? 1 : 0) ||
            trace.Attempts.Length != trace.ModelCalls || trace.ToolCalls != state.Invocations.Length ||
            state.Invocations.Any(i => i.Call.Name != lookup.Name || i.RunId != trace.RunId) || lookup.Count != calls ||
            stalled && (trace.Failure != RunFailure.Limit || !state.Invocations.Any(i => i.Status == InvocationStatus.Rejected)) ||
            scenario == "uncertain" && state.Invocations.Single().Status != InvocationStatus.Uncertain)
            throw new InvalidDataException("Unexpected execution or settlement.");

        if (scenario == "correct")
        {
            var observations = model.Requests[^1].Messages.SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().ToDictionary(r => r.CallId, r => (string)r.Result!);
            var view = JsonElement.Parse(observations["fixed"]);
            var evidence = configured ? view.GetProperty("preview").GetString() : view.GetString();
            if (state.Invocations.Single(i => i.Call.CallId == "wrong").Status != InvocationStatus.Rejected ||
                configured && !observations["wrong"].Contains("invalid_arguments", StringComparison.Ordinal) ||
                evidence?.StartsWith("version=7;", StringComparison.Ordinal) != true ||
                result.Messages[^1].Content is not [TextBlock { Text: "7" }])
                throw new InvalidDataException("Correction did not preserve the fact.");
        }
        long estimated = trace.Attempts.Sum(m => m.EstimatedInputTokens!.Value);
        if (invalid || !enabled && (sums.Count != 0 || spans.Count != 0) ||
            enabled && (sums["agentfletch.runs"] != 1 || broken && sums.Count != 1))
            throw new InvalidDataException("Unexpected signal configuration or dimensions.");
        if (enabled)
        {
            var root = spans.Single(s => s.OperationName == "agentfletch.run");
            var receipts = spans.Where(s => s.OperationName == "agentfletch.tool").ToList();
            if (root.GetTagItem("outcome") as string != expected.ToString() ||
                spans.Count != 1 + trace.ModelCalls + trace.Receipts.Length ||
                spans.Any(s => s != root && (s.ParentSpanId != root.SpanId || s.Duration < TimeSpan.Zero)) ||
                !receipts.Select(s => s.GetTagItem("outcome") as string).SequenceEqual(trace.Receipts.Select(r => r.Status.ToString())) ||
                receipts.Count(s => s.GetTagItem("dispatched") is true) != calls)
                throw new InvalidDataException("Unexpected settled spans.");
        }
        if (configured && (sums["agentfletch.run.duration"] != 1 || sums["agentfletch.model.duration"] != trace.ModelCalls ||
            sums["agentfletch.model.attempts"] != trace.ModelCalls || sums["agentfletch.model.estimated_input"] != estimated ||
            sums.ContainsKey("agentfletch.model.tokens") || sums["agentfletch.tool.proposals"] != trace.ToolCalls ||
            sums["agentfletch.tool.dispatches"] != calls || sums["agentfletch.tool.receipts"] != trace.Receipts.Length))
            throw new InvalidDataException("Unexpected settled counters.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            scripted = true,
            scenario,
            repetition,
            configured,
            selected = lookup.Name,
            nativeCalls = calls,
            trace.ModelCalls,
            estimated,
            elapsedMs = trace.Elapsed.TotalMilliseconds,
            status = trace.Status.ToString(),
            failure = trace.Failure?.ToString()
        }));
        return estimated;
    }

    private sealed class Lookup : ITool<string, string>
    {
        public string Name => "lookup";
        public string Description => "Look up a synthetic version.";
        public int Count { get; private set; }
        public ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Count++;
            if (context.CallId == "lost") throw new IOException();
            return ValueTask.FromResult("version=7;" + new string('x', 4096));
        }
    }
}
