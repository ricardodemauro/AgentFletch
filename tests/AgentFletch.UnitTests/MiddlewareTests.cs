using System.Text.Json;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public partial class ToolLoopTests
{
    private async Task<RunResult> ExecuteAsync(AgentDefinition agent)
    {
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        return await runner.RunAsync(agent, thread.Id, "ask", Token);
    }

    [Fact]
    public async Task OrderedScopesRouteCallsAndCheckpointEffectiveArguments()
    {
        List<string> trace = [];
        AfterCall Enter(string label)
        {
            trace.Add(label);
            return (outcome, _) =>
            {
                trace.Add($"{label}-{outcome}");
                return default;
            };
        }

        using var unused = new ScriptedChatClient();
        using var model = new ScriptedChatClient(Round(Call("A"), Call("B")), Answer());
        var agent = new AgentDefinition("id", "", unused, [_tool], middleware: new(
            run: [(_, next, _) => { next(Enter("outer")); return default; },
                (_, next, _) => { next(Enter("inner")); return default; }],
            model: [(ctx, next, _) =>
            {
                next(model, temperature: 0.2f, after: Enter($"model{ctx.CallNumber}"));
                return default;
            }],
            tool: [(ctx, next, _) =>
            {
                next(JsonSerializer.SerializeToElement(new { input = ctx.Call.CallId + "!" }),
                    Enter(ctx.Call.CallId));
                return default;
            }, (ctx, next, _) =>
            {
                next(after: Enter(ctx.Call.Arguments.GetProperty("input").GetString()!));
                return default;
            }]));
        var result = await ExecuteAsync(agent);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Empty(unused.Requests);
        Assert.All(model.Requests, r => Assert.Equal(0.2f, r.Options!.Temperature));
        Assert.Equal(["outer", "inner", "model1", "model1-Succeeded", "A", "A!", "B", "B!",
            "A!-Succeeded", "A-Succeeded", "B!-Succeeded", "B-Succeeded", "model2",
            "model2-Succeeded", "inner-Succeeded", "outer-Succeeded"], trace);
        Assert.Equal(["A", "B"], _tool.Calls.Select(c => c.CallId));
        var snapshot = await _store.ReadAsync(result.Run.ThreadId, Token);
        Assert.All(snapshot.Invocations, invocation =>
        {
            var expected = invocation.Call.CallId + "!";
            Assert.Equal(expected, invocation.Call.Arguments.GetProperty("input").GetString());
            Assert.Equal(expected, invocation.Result!.Details!.Value.GetString());
        });
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("size")]
    [InlineData("policy")]
    [InlineData("deny")]
    [InlineData("double")]
    public async Task InvalidRewriteOrDeniedToolNeverExecutes(string scenario)
    {
        using var model = new ScriptedChatClient(Round(Call("A")), Answer());
        var result = await ExecuteAsync(new("id", "", model, [_tool],
            allowTool: (_, call) => call.Arguments.GetProperty("input").GetString() != "forbidden",
            middleware: new(tool: [(_, next, _) =>
            {
                switch (scenario)
                {
                    case "schema": next(JsonElement.Parse("""{"input":123}""")); break;
                    case "size": next(JsonSerializer.SerializeToElement(new { input = new string('a', 65536) })); break;
                    case "policy": next(JsonElement.Parse("""{"input":"forbidden"}""")); break;
                    case "double": next(); next(); break;
                }
                return default;
            }])));
        Assert.Empty(_tool.Calls);
        Assert.Equal(1, result.Run.ToolCalls);
        Assert.Equal(scenario == "double" ? RunFailure.Tool : null, result.Run.Failure);
        var invocation = Assert.Single((await _store.ReadAsync(result.Run.ThreadId, Token)).Invocations);
        Assert.Equal(InvocationStatus.Rejected, invocation.Status);
        Assert.Equal("A", invocation.Result!.CallId);
        Assert.Null(invocation.StartedUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DenialPreventsModelDispatch(bool atRun)
    {
        using var model = new ScriptedChatClient(Answer());
        var result = await ExecuteAsync(new("id", "", model, middleware: new(
            run: [(_, next, _) => { if (!atRun) next(); return default; }],
            model: [(_, _, _) => default])));
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Equal(0, result.Run.ModelCalls);
        Assert.Empty(model.Requests);
        Assert.Null((await _store.ReadAsync(result.Run.ThreadId, Token)).Thread.ActiveRunId);
    }

    [Fact]
    public async Task BeforeAndAfterExceptionsUnwindWithoutLeakingDetails()
    {
        using var model = new ScriptedChatClient(Answer());
        List<MiddlewareOutcome> log = [];
        var result = await ExecuteAsync(new("id", "", model, middleware: new(model: [
            (_, next, _) => { next(after: (outcome, _) => { log.Add(outcome); return default; }); return default; },
            (_, next, _) => { next(after: (_, _) => throw new Exception("secret")); return default; },
            (_, _, _) => throw new Exception("secret")])));
        Assert.Empty(model.Requests);
        Assert.Equal([MiddlewareOutcome.Failed], log);
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result));
        Assert.Null((await _store.ReadAsync(result.Run.ThreadId, Token)).Thread.ActiveRunId);
    }

    [Fact]
    public async Task ConcurrentAndRetainedContinuationsCannotReplayTool()
    {
        using var model = new ScriptedChatClient(Round(Call("A")), Answer());
        ToolNext? retained = null;
        int invalid = 0;
        var result = await ExecuteAsync(new("id", "", model, [_tool], middleware: new(
            tool: [async (_, next, token) =>
            {
                retained = next;
                void Attempt()
                {
                    try { next(); }
                    catch (InvalidOperationException) { Interlocked.Increment(ref invalid); }
                }
                await Task.WhenAll(Task.Run(Attempt, token), Task.Run(Attempt, token));
            }])));
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(1, invalid);
        Assert.Throws<InvalidOperationException>(() => retained!());
        Assert.Single(_tool.Calls);
    }

    private static readonly ChatScript Fault = new([], Fault: new Exception("secret"));
    private static ValueTask Retry(ModelContext context, ModelNext next, CancellationToken token)
    {
        next(retryOnce: true);
        return default;
    }

    [Theory]
    [InlineData(false, 3, 1, RunFailure.Model)]
    [InlineData(true, 1, 1, RunFailure.Limit)]
    [InlineData(true, 2, 2, null)]
    [InlineData(true, 3, 2, RunFailure.Model)]
    public async Task RetryIsExplicitBoundedAndCounted(bool enabled, int max, int expected, RunFailure? failure)
    {
        using var model = new ScriptedChatClient(Fault, max == 3 ? Fault : Answer(), Answer());
        List<int> attempts = [];
        var result = await ExecuteAsync(new("id", "", model, limits: new(maxModelCalls: max),
            middleware: new(model: [(ctx, next, _) =>
            {
                attempts.Add(ctx.CallNumber);
                next(retryOnce: enabled);
                return default;
            }])));
        Assert.Equal(failure, result.Run.Failure);
        Assert.Equal(expected, result.Run.ModelCalls);
        Assert.Equal(expected, model.Requests.Length);
        Assert.Equal(Enumerable.Range(1, expected), attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeverRetryAfterDeltaOrCommittedTool(bool effect)
    {
        using var model = new ScriptedChatClient(effect ? Round(Call("A")) :
            Fault with { Updates = [new(ChatRole.Assistant, "partial")] }, Fault, Answer());
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var events = await runner.StreamAsync(new("id", "", model, [_tool], middleware: new(model: [Retry])),
            thread.Id, "ask", Token).ToListAsync(Token);
        Assert.Equal(RunFailure.Model, Assert.Single(events.OfType<RunError>()).Failure);
        Assert.Equal(effect ? 2 : 1, model.Requests.Length);
        if (effect)
            Assert.Single(_tool.Calls);
        else
            Assert.Equal("partial", Assert.Single(events.OfType<TextDelta>()).Text);
    }

    [Fact(Timeout = 10000)]
    public async Task CancellationWhileInMiddlewareWaitsForUnwind()
    {
        var gate = new ChatBarrier();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var model = new ScriptedChatClient(Answer());
        MiddlewareOutcome? observed = null;
        var agent = new AgentDefinition("id", "", model, middleware: new(run: [
            async (_, next, token) =>
            {
                next((outcome, _) => { observed = outcome; return default; });
                await gate.WaitAsync(token);
            }]));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var pending = runner.RunAsync(agent, thread.Id, "ask", cancel.Token);
        await gate.Entered.WaitAsync(Token);
        Assert.NotNull((await _store.ReadAsync(thread.Id, Token)).Thread.ActiveRunId);
        await cancel.CancelAsync();
        Assert.Equal(RunStatus.Cancelled, (await pending).Run.Status);
        Assert.Equal(MiddlewareOutcome.Cancelled, observed);
        Assert.Empty(model.Requests);
        Assert.Null((await _store.ReadAsync(thread.Id, Token)).Thread.ActiveRunId);
    }

    [Fact]
    public async Task AfterFailurePreservesSettledToolAndRejectsRemainingCalls()
    {
        using var model = new ScriptedChatClient(Round(Call("A"), Call("B")), Answer());
        var result = await ExecuteAsync(new("id", "", model, [_tool], middleware: new(
            tool: [(_, next, _) =>
            {
                next(after: (_, _) => throw new Exception("secret"));
                return default;
            }])));
        Assert.Equal(RunFailure.Tool, result.Run.Failure);
        Assert.Equal("A", Assert.Single(_tool.Calls).CallId);
        Assert.Single(model.Requests);
        var snapshot = await _store.ReadAsync(result.Run.ThreadId, Token);
        Assert.Equal([InvocationStatus.Succeeded, InvocationStatus.Rejected],
            snapshot.Invocations.Select(item => item.Status));
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public async Task InvalidOptionsCannotReachProvider()
    {
        using var model = new ScriptedChatClient(Answer());
        var result = await ExecuteAsync(new("id", "", model, middleware: new(
            model: [(_, next, _) => { next(temperature: float.NaN); return default; }])));
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task DenialAfterToolDispatchPreservesCompletePairInLaterContext()
    {
        using var model = new ScriptedChatClient(Round(Call("A")), Answer());
        var agent = new AgentDefinition("id", "", model, [_tool], middleware: new(
            model: [(ctx, next, _) =>
            {
                if (ctx.CallNumber == 1)
                    next();
                return default;
            }]));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var denied = await runner.RunAsync(agent, thread.Id, "first", Token);
        Assert.Equal(RunFailure.Rejected, denied.Run.Failure);
        Assert.Equal(1, denied.Run.ModelCalls);
        var result = await runner.RunAsync(agent, thread.Id, "second", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Single(_tool.Calls);
        Assert.Collection(model.Requests[1].Messages,
            message => Assert.Equal(agent.SystemInstructions, message.Text),
            message => Assert.Equal("first", message.Text),
            message => Assert.Equal("A", Assert.IsType<FunctionCallContent>(Assert.Single(message.Contents)).CallId),
            message => Assert.Equal("A", Assert.IsType<FunctionResultContent>(Assert.Single(message.Contents)).CallId),
            message => Assert.Equal("second", message.Text));
    }

    [Theory(Timeout = 10000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedGuardCannotForwardInputOnFollowUp(bool timeout)
    {
        var token = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var model = new ScriptedChatClient(Answer());
        var guard = new ChatBarrier();
        var agent = new AgentDefinition("id", "", model,
            limits: new(timeout: timeout ? TimeSpan.FromSeconds(1) : null),
            middleware: new(run: [async (ctx, next, stop) =>
            {
                if (ctx.Input == "unchecked")
                    await guard.WaitAsync(stop);
                next();
            }]));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var pending = runner.RunAsync(agent, thread.Id, "unchecked", cancel.Token);
        await guard.Entered.WaitAsync(token);
        if (!timeout)
            await cancel.CancelAsync();
        var run = (await pending).Run;
        Assert.Equal(timeout ? RunStatus.Failed : RunStatus.Cancelled, run.Status);
        Assert.Equal(timeout ? RunFailure.Timeout : null, run.Failure);
        Assert.Equal(0, run.ModelCalls);
        Assert.Equal(0, run.ToolCalls);
        var result = await runner.RunAsync(agent, thread.Id, "allowed", token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Equal("unchecked", Assert.IsType<TextBlock>(Assert.Single(snapshot.Messages[0].Content)).Text);
        Assert.Equal([agent.SystemInstructions, "allowed"], Assert.Single(model.Requests).Messages.Select(m => m.Text));
    }
}
