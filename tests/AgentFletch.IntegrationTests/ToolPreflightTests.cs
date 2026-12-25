using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public class ToolPreflightTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);

    private async Task<IAgentStore> StoreAsync(bool durable) =>
        durable ? await SqliteAgentStore.OpenAsync(_folder.FullName, Token) : new InMemoryAgentStore();

    private sealed record Input([Range(0, 5)] double Count, [Range(1, 5)] int Limit = 0);

    private sealed class Probe : ITool<Input, string>
    {
        public string Name => "probe";
        public string Description => "Record invocation.";
        public List<string> Calls { get; } = [];
        public ValueTask<string> ExecuteAsync(Input input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context.CallId);
            return ValueTask.FromResult("done");
        }
    }

    private static FunctionCallContent Call(string id, string name = "probe", double count = 0, bool omit = false)
    {
        Dictionary<string, object?> args = new() { ["count"] = count };
        if (!omit)
            args.Add("limit", 5);
        return new(id, name, args);
    }

    private static ChatScript Batch(params FunctionCallContent[] calls) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [.. calls]) { FinishReason = ChatFinishReason.ToolCalls }]);

    private static ChatScript Answer(ChatBarrier? gate = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop }], gate);

    private sealed record Label([StringLength(3, MinimumLength = 2)] string LabelText = "invalid");

    private sealed record Nested(List<Label>? Labels = null)
    {
        [StringLength(3, MinimumLength = 2)]
        public string? Alias { get; init; } = "x";
    }

    private sealed class DefaultsProbe<T>(string name) : ITool<T, string>
    {
        public string Name => name;
        public string Description => "Record a bound input.";
        public List<string> Calls { get; } = [];
        public ValueTask<string> ExecuteAsync(T input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context.CallId);
            return ValueTask.FromResult("done");
        }
    }

    private class BaseInput
    {
        [Required, StringLength(3)] public virtual string? Name { get; init; }
        [Range(0, 5)] public virtual double? Amount { get; init; }
    }

    private sealed class DerivedInput : BaseInput
    {
        public override string? Name { get; init; }
        public override double? Amount { get; init; } = 6;
    }

    private sealed record Floating(double Value = double.PositiveInfinity)
    {
        public float? Limit { get; init; } = float.NegativeInfinity;
        public List<double?[]>? Samples { get; init; } = [[null, double.NaN]];
        private float? _scaled;
        public float? Scale
        {
            get => _scaled;
            init => _scaled = value * 2;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InheritedRulesAndFiniteValuesBeforeAndAfterBinding(bool durable, bool inherited)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var derived = new DefaultsProbe<DerivedInput>("derived");
        var floating = new DefaultsProbe<Floating>("floating");
        var name = inherited ? derived.Name : floating.Name;
        FunctionCallContent Proposal(string call, string args) =>
            new(call, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(args)!);
        var valid = inherited ? """{"name":"ok","amount":5}""" :
            """{"value":1,"limit":null,"samples":[[null,2]],"scale":1}""";
        FunctionCallContent[] invalid = inherited ?
        [
            Proposal("required", """{"amount":1}"""),
            Proposal("blank", """{"name":" ","amount":1}"""),
            Proposal("length", """{"name":"long","amount":1}"""),
            Proposal("range", """{"name":"ok","amount":6}"""),
            Proposal("default", """{"name":"ok"}"""),
            Proposal("rewrite", valid)
        ] :
        [
            Proposal("constructor", """{"limit":1,"samples":null}"""),
            Proposal("initializer", """{"value":1,"samples":null}"""),
            Proposal("collection", """{"value":1,"limit":1}"""),
            Proposal("setter", """{"value":1,"limit":1,"samples":null,"scale":3e38}"""),
            Proposal("rewrite", valid)
        ];
        using var model = new ScriptedChatClient(Batch(invalid), Answer(), Batch(Proposal("valid", valid)), Answer());
        List<string> entered = [];
        var agent = new AgentDefinition("id", "", model, [derived, floating], middleware: new(tool: [(ctx, next, _) =>
        {
            entered.Add(ctx.Call.CallId);
            next(ctx.Call.CallId == "rewrite" ? JsonElement.Parse(inherited ? """{"name":"long","amount":1}""" : "{}") : null);
            return default;
        }]));
        var events = await runner.StreamAsync(agent, id, "reject", Token).ToListAsync(Token);
        Assert.Empty(derived.Calls.Concat(floating.Calls));
        Assert.Equal(["rewrite"], entered);
        Assert.Empty(events.OfType<ToolStarted>());
        Assert.Empty(events.OfType<ToolEnded>());
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Equal(invalid.Select(c => c.CallId), snapshot.Invocations.Select(i => i.Result!.CallId));
        Assert.All(snapshot.Invocations, i =>
        {
            Assert.Equal(InvocationStatus.Rejected, i.Status);
            Assert.True(i.Result!.IsError);
        });
        Assert.Equal(RunStatus.Completed, Assert.Single(snapshot.Runs).Status);
        Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, id, "accept", Token)).Run.Status);
        Assert.Equal(["valid"], derived.Calls.Concat(floating.Calls));
        Assert.Equal(InvocationStatus.Succeeded, (await store.ReadAsync(id, Token)).Invocations[^1].Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EffectiveStringLengthsBeforeAndAfterRewrite(bool durable)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var label = new DefaultsProbe<Label>("label");
        var nested = new DefaultsProbe<Nested>("nested");
        using var model = new ScriptedChatClient(Batch(
            new("explicit", "label", new Dictionary<string, object?> { ["labelText"] = "invalid" }),
            new("default", "label", new Dictionary<string, object?>()),
            new("rewrite", "label", new Dictionary<string, object?> { ["labelText"] = "ok" }),
            new("initializer", "nested", new Dictionary<string, object?>()),
            new("list", "nested", new Dictionary<string, object?> { ["labels"] = new[] { new { } }, ["alias"] = null })),
            Answer());
        List<string> entered = [];
        var agent = new AgentDefinition("id", "", model, [label, nested], middleware: new(tool: [(ctx, next, _) =>
        {
            entered.Add(ctx.Call.CallId);
            next(ctx.Call.CallId == "rewrite" ? JsonElement.Parse("{}") : null);
            return default;
        }]));
        var events = await runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token);
        Assert.Empty(label.Calls);
        Assert.Empty(nested.Calls);
        Assert.Equal(["rewrite"], entered);
        Assert.Empty(events.OfType<ToolStarted>());
        Assert.Empty(events.OfType<ToolEnded>());
        var state = await store.ReadAsync(id, Token);
        Assert.Equal(["explicit", "default", "rewrite", "initializer", "list"], state.Invocations.Select(i => i.Result!.CallId));
        Assert.All(state.Invocations, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
        Assert.Equal(RunStatus.Completed, Assert.Single(state.Runs).Status);
    }

    private sealed record ValidLabel([StringLength(3, MinimumLength = 2)] string LabelText = "ok");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidStringDefaultsExecuteOncePerCall(bool durable)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var tool = new DefaultsProbe<ValidLabel>("label");
        using var model = new ScriptedChatClient(Batch(
            new("default", "label", new Dictionary<string, object?>()),
            new("rewrite", "label", new Dictionary<string, object?> { ["labelText"] = "abc" })), Answer());
        var agent = new AgentDefinition("id", "", model, [tool], middleware: new(tool: [(ctx, next, _) =>
        {
            next(ctx.Call.CallId == "rewrite" ? JsonElement.Parse("{}") : null);
            return default;
        }]));
        var events = await runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token);
        Assert.Equal(["default", "rewrite"], tool.Calls);
        Assert.Equal(2, events.OfType<ToolStarted>().Count());
        Assert.Equal(2, events.OfType<ToolEnded>().Count());
        var state = await store.ReadAsync(id, Token);
        Assert.Equal(2, state.Invocations.Length);
        Assert.All(state.Invocations, i => Assert.Equal(InvocationStatus.Succeeded, i.Status));
        Assert.Equal(RunStatus.Completed, Assert.Single(state.Runs).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsInvalidNumbersAndOmittedDefaultsBeforeAndAfterRewrite(bool durable)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var tool = new Probe();
        using var model = new ScriptedChatClient(Batch(Call("tiny", count: -1e-100), Call("default", omit: true),
            Call("rewrite"), Call("omit")), Answer());
        List<string> entered = [];
        var agent = new AgentDefinition("id", "", model, [tool], middleware: new(tool: [(ctx, next, _) =>
        {
            entered.Add(ctx.Call.CallId);
            next(ctx.Call.CallId switch
            {
                "rewrite" => JsonElement.Parse("""{"count":-1e-100,"limit":1}"""),
                "omit" => JsonElement.Parse("""{"count":1}"""),
                _ => null
            });
            return default;
        }]));
        var events = await runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token);
        Assert.Empty(tool.Calls);
        Assert.Equal(["rewrite", "omit"], entered);
        Assert.Empty(events.OfType<ToolStarted>());
        Assert.Empty(events.OfType<ToolEnded>());
        Assert.Equal(RunStatus.Completed, Assert.Single(events.OfType<RunEnded>()).Result.Run.Status);
        var invocations = (await store.ReadAsync(id, Token)).Invocations;
        Assert.Equal(["tiny", "default", "rewrite", "omit"], invocations.Select(i => i.Result!.CallId));
        Assert.All(invocations, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidUnicodeRejectsWholeBatchAndThreadCanRunAgain(bool durable, bool badName)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var tool = new Probe();
        using var model = new ScriptedChatClient(Batch(Call("first"), badName ? Call("b", "bad\uDC00") : Call("\uD800")),
            Batch(Call("😀")), Answer());
        var agent = new AgentDefinition("id", "", model, [tool]);
        var events = await runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token);
        Assert.Equal(RunFailure.Model, Assert.Single(events.OfType<RunEnded>()).Result.Run.Failure);
        Assert.Empty(events.OfType<ToolStarted>());
        Assert.Empty(tool.Calls);
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Empty(snapshot.Invocations);
        Assert.Single(snapshot.Messages);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, id, "again", Token)).Run.Status);
        Assert.Equal(["😀"], tool.Calls);
        Assert.Equal("😀", Assert.Single((await store.ReadAsync(id, Token)).Invocations).Result!.CallId);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreparationFailureAbortsBatchButDenialOnlyRejectsOne(bool durable, bool throws)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var tool = new Probe();
        using var model = new ScriptedChatClient(Batch(Call("a"), Call("b"), Call("c")), Answer());
        var gate = new ChatBarrier();
        List<(string, MiddlewareOutcome)> exits = [];
        var agent = new AgentDefinition("id", "", model, [tool], middleware: new(tool: [
            (ctx, next, _) =>
            {
                next(after: (outcome, _) => { exits.Add((ctx.Call.CallId, outcome)); return default; });
                return default;
            },
            async (ctx, next, token) =>
            {
                if (ctx.Call.CallId != "b")
                    next();
                else
                {
                    await gate.WaitAsync(token);
                    if (throws)
                        await Task.WhenAll(Task.Run(() => next(), token), Task.Run(() => next(), token));
                }
            }]));
        var execution = runner.StreamAsync(agent, id, "ask", Token).ToListAsync(Token).AsTask();
        try
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Empty(tool.Calls);
            Assert.Empty((await store.ReadAsync(id, Token)).Invocations);
        }
        finally { gate.Release(); }
        var events = await execution;
        Assert.Equal(throws ? [] : new[] { "a", "c" }, tool.Calls);
        Assert.Equal(tool.Calls.Count, events.OfType<ToolStarted>().Count());
        Assert.Equal(tool.Calls.Count, events.OfType<ToolEnded>().Count());
        var run = Assert.Single(events.OfType<RunEnded>()).Result.Run;
        Assert.Equal(throws ? RunFailure.Tool : null, run.Failure);
        Assert.Equal(3, run.ToolCalls);
        Assert.Equal(throws ? 1 : 2, model.Requests.Length);
        var other = throws ? MiddlewareOutcome.Rejected : MiddlewareOutcome.Succeeded;
        Assert.Equal([("a", other), ("b", throws ? MiddlewareOutcome.Failed : MiddlewareOutcome.Rejected), ("c", other)], exits);
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(["a", "b", "c"], snapshot.Invocations.Select(i => i.Result!.CallId));
        if (throws)
            Assert.All(snapshot.Invocations, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteeringAfterCommittedTextCannotRetryLaterProviderFailure(bool durable)
    {
        var store = await StoreAsync(durable);
        var runner = new AgentRunner(store);
        var id = (await runner.CreateThreadAsync("id", Token)).Id;
        var gate = new ChatBarrier();
        using var model = new ScriptedChatClient(Answer(gate), new([], Fault: new IOException()), Answer());
        var agent = new AgentDefinition("id", "", model, middleware: new(model: [
            (_, next, _) => { next(retryOnce: true); return default; }]));
        var execution = runner.RunAsync(agent, id, "ask", Token);
        try
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            await runner.EnqueueAsync(agent, id, QueuedInputKind.Steering, "more", "s", Token);
        }
        finally { gate.Release(); }
        var result = await execution;
        Assert.Equal(2, model.Requests.Length);
        Assert.Equal(2, result.Run.ModelCalls);
        Assert.Equal(RunFailure.Model, result.Run.Failure);
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(["ask", "ok", "more"], snapshot.Messages.Select(m => Assert.IsType<TextBlock>(Assert.Single(m.Content)).Text));
    }
}
