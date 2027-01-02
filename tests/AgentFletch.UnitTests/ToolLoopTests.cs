using System.Collections.Immutable;
using System.Text.Json.Nodes;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public partial class ToolLoopTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly InMemoryAgentStore _store = new();
    private readonly Probe _tool = new();

    private sealed class Probe(string name = "echo") : ITool<string, string>
    {
        public string Name => name;
        public string Description => "Echo text.";
        public List<ToolContext> Calls { get; } = [];
        public Func<string, CancellationToken, Task<string>> Action { get; set; } = (text, _) => Task.FromResult(text);

        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context);
            return await Action(input, cancellationToken);
        }
    }

    private static FunctionCallContent Call(string id, string name = "echo") =>
        new(id, name, new Dictionary<string, object?> { ["input"] = id });

    private static ChatScript Round(params AIContent[] contents) =>
        new([new(ChatRole.Assistant, contents) { FinishReason = ChatFinishReason.ToolCalls }]);

    private static ChatScript Answer(string text = "done") =>
        new([new(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }]);

    [Fact(Timeout = 10000)]
    public async Task OrderedCheckpointsAndHistoryAcrossRoundsAndRuns()
    {
        var gate = new ChatBarrier();
        _tool.Action = async (input, token) =>
        {
            if (input == "A")
                await gate.WaitAsync(token);
            return input;
        };
        using var model = new ScriptedChatClient(
            Round(new TextContent("first"), Call("A"), new TextContent("then"), Call("a")),
            Answer(), Answer("next"));
        var agent = new AgentDefinition("id", "rules", model, [_tool]);
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var pending = runner.StreamAsync(agent, thread.Id, "ask", Token).ToListAsync(Token).AsTask();
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var active = await _store.ReadAsync(thread.Id, Token);
        try
        {
            Assert.Equal([InvocationStatus.Executing, InvocationStatus.Pending], active.Invocations.Select(i => i.Status));
            Assert.Single(_tool.Calls);
            Assert.Single(model.Requests);
            var run = Assert.Single(active.Runs);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _store.BeginToolAsync(thread.Id, run.Id, active.Thread.Revision, "A", Token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _store.BeginToolAsync(thread.Id, run.Id, active.Thread.Revision, "a", Token).AsTask());
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _store.CommitAsync(run with { Status = RunStatus.Completed }, active.Thread.Revision, [], Token).AsTask());
            var wrong = new AgentMessage(thread.Id, run.Id, 2, DateTimeOffset.UtcNow, MessageRole.Tool,
                [new ToolResultBlock("a", "echo", "wrong", false)]);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _store.CommitAsync(run, active.Thread.Revision, [wrong], Token).AsTask());
            Assert.Same(active, await _store.ReadAsync(thread.Id, Token));
        }
        finally { gate.Release(); }

        var events = await pending.WaitAsync(Token);
        var result = Assert.IsType<RunEnded>(events[^1]).Result;
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(2, result.Run.ToolCalls);
        Assert.Equal(["A", "a"], _tool.Calls.Select(c => c.CallId));
        Assert.Equal(["A", "a"], events.OfType<ToolStarted>().Select(e => e.CallId));
        Assert.Equal(["A", "a"], events.OfType<ToolEnded>().Select(e => e.CallId));
        Assert.Equal(result.Messages.ToArray(), events.OfType<MessageEnded>().Select(e => e.Message));
        var snapshot = await _store.ReadAsync(thread.Id, Token);
        Assert.All(snapshot.Invocations, item =>
        {
            Assert.Equal(InvocationStatus.Succeeded, item.Status);
            Assert.Equal(item.Call.CallId, item.Result!.Details!.Value.GetString());
        });
        Assert.All(active.Invocations, i => Assert.Null(i.Result));
        await runner.RunAsync(agent, thread.Id, "again", Token);
        Assert.Equal(3, model.Requests.Length);
        Assert.All(model.Requests, request =>
        {
            var declaration = Assert.Single(request.Options!.Tools!);
            Assert.Same(agent.ToolRegistry["echo"].Declaration, declaration);
            Assert.False(declaration is AIFunction);
        });
        foreach (var request in model.Requests.Skip(1))
        {
            Assert.Equal([agent.SystemInstructions, "ask"], request.Messages.Take(2).Select(m => m.Text));
            Assert.Collection(request.Messages[2].Contents,
                c => Assert.Equal("first", Assert.IsType<TextContent>(c).Text),
                c => Assert.Equal("A", Assert.IsType<FunctionCallContent>(c).CallId),
                c => Assert.Equal("then", Assert.IsType<TextContent>(c).Text),
                c => Assert.Equal("a", Assert.IsType<FunctionCallContent>(c).CallId));
            Assert.Equal(["A", "a"], request.Messages.Skip(3).Take(2)
                .Select(m => Assert.IsType<FunctionResultContent>(Assert.Single(m.Contents)).CallId));
        }
        Assert.Equal(5, model.Requests[1].Messages.Length);
        Assert.Equal(["done", "again"], model.Requests[2].Messages.Skip(5).Select(m => m.Text));
    }

    [Fact]
    public async Task UnknownInvalidAndDeniedReceiveMatchedErrorsWithoutLifecycle()
    {
        using var model = new ScriptedChatClient(Round(Call("unknown", "Echo"),
            new FunctionCallContent("empty", "echo", new Dictionary<string, object?>()),
            Call("denied"), Call("policy-error")), Answer());
        var agent = new AgentDefinition("id", "", model, [_tool], allowTool: (_, call) =>
            call.CallId == "denied" ? false : throw new Exception("secret"));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var events = await runner.StreamAsync(agent, thread.Id, "ask", Token).ToListAsync(Token);
        Assert.Empty(_tool.Calls);
        Assert.Empty(events.OfType<ToolStarted>());
        Assert.Empty(events.OfType<ToolEnded>());
        Assert.Equal(4, Assert.IsType<RunEnded>(events[^1]).Result.Run.ToolCalls);
        var errors = model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
        Assert.Equal(["unknown", "empty", "denied", "policy-error"], errors.Select(r => r.CallId));
        Assert.All(errors, error => Assert.Equal("Tool request rejected.", error.Result));
        Assert.All((await _store.ReadAsync(thread.Id, Token)).Invocations, item =>
        {
            Assert.Equal(InvocationStatus.Rejected, item.Status);
            Assert.Null(item.StartedUtc);
            Assert.True(item.Result!.IsError);
        });
    }

    [Fact]
    public async Task UndeclaredGrepFieldRejectsBeforeDispatchAndReturnsMatchedError()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var tools = FileSystemTools.Create(new(root.FullName), [new("work", root.FullName)]);
            var args = new Dictionary<string, object?> { ["root"] = "work", ["text"] = "marker", ["path"] = "extra" };
            using var model = new ScriptedChatClient(Round(new FunctionCallContent("find", "grep", args)), Answer());
            var agent = new AgentDefinition("reader", "", model, tools);
            var runner = new AgentRunner(_store);
            var thread = await runner.CreateThreadAsync(agent.Id, Token);
            var events = await runner.StreamAsync(agent, thread.Id, "find marker", Token).ToListAsync(Token);

            Assert.Empty(events.OfType<ToolStarted>());
            Assert.Empty(events.OfType<ToolEnded>());
            var run = Assert.IsType<RunEnded>(events[^1]).Result.Run;
            Assert.Equal(RunStatus.Completed, run.Status);
            Assert.Equal(1, run.ToolCalls);
            Assert.Equal(2, run.ModelCalls);
            var invocation = Assert.Single((await _store.ReadAsync(thread.Id, Token)).Invocations);
            Assert.Equal(InvocationStatus.Rejected, invocation.Status);
            Assert.Null(invocation.StartedUtc);
            Assert.True(invocation.Result!.IsError);
            var error = Assert.Single(model.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
            Assert.Equal("find", error.CallId);
            Assert.Equal("Tool request rejected.", error.Result);
        }
        finally { root.Delete(); }
    }

    [Fact]
    public async Task PreservesWellFormedArgumentStringsAndCharacters()
    {
        var literal = Call("literal");
        literal.Arguments!["input"] = '\uFFFD';
        var scalar = Call("scalar");
        scalar.Arguments!["input"] = JsonValue.Create("x\U0001F600");
        using var model = new ScriptedChatClient(Round(literal, scalar), Answer());
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var result = await runner.RunAsync(new("id", "", model, [_tool]), thread.Id, "ask", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(["\uFFFD", "x\U0001F600"], result.Messages.SelectMany(m => m.Content)
            .OfType<ToolResultBlock>().Select(r => r.Details!.Value.GetString()));
        Assert.Equal(2, _tool.Calls.Count);
    }

    [Theory]
    [InlineData("fragment")]
    [InlineData("mapping")]
    [InlineData("informational")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("high-surrogate")]
    [InlineData("low-surrogate")]
    [InlineData("nested-surrogate")]
    [InlineData("key-surrogate")]
    [InlineData("char-surrogate")]
    [InlineData("node-surrogate")]
    [InlineData("nested-node-surrogate")]
    [InlineData("truncated")]
    [InlineData("fault")]
    [InlineData("wrong-finish")]
    [InlineData("missing-id")]
    public async Task UnusableProposalsNeverRunOrInventHistory(string scenario)
    {
        var call = Call("original");
        var round = Round(call);
        switch (scenario)
        {
            case "fragment": round = Round(new FunctionCallContent("original", "echo")); break;
            case "mapping": call.Exception = new Exception("secret"); break;
            case "informational": call.InformationalOnly = true; break;
            case "duplicate": round = Round(call, Call("original")); break;
            case "oversized": call.Arguments!["input"] = new string('x', 65536); break;
            case "high-surrogate": call.Arguments!["input"] = "left\ud800right"; break;
            case "low-surrogate": call.Arguments!["input"] = "\udfff"; break;
            case "nested-surrogate": call.Arguments!["input"] = new[] { new { value = "x\ud800" } }; break;
            case "key-surrogate": call.Arguments!["bad\udfff"] = "value"; break;
            case "char-surrogate": call.Arguments!["input"] = '\ud800'; break;
            case "node-surrogate": call.Arguments!["input"] = JsonValue.Create("\ud800"); break;
            case "nested-node-surrogate": call.Arguments!["input"] = new JsonArray(new JsonObject { ["text"] = "\udfff" }); break;
            case "truncated": round.Updates[0].FinishReason = null; break;
            case "fault": round = round with { Fault = new Exception("secret") }; break;
            case "wrong-finish": round.Updates[0].FinishReason = ChatFinishReason.Stop; break;
            case "missing-id": round = Round(Call(" ")); break;
        }
        using var model = new ScriptedChatClient(round);
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var result = await runner.RunAsync(new("id", "", model, [_tool]), thread.Id, "ask", Token);
        Assert.Equal(RunFailure.Model, result.Run.Failure);
        Assert.Empty(result.Messages);
        Assert.Empty(_tool.Calls);
        Assert.Single(model.Requests);
        if (scenario == "missing-id")
            Assert.Empty(result.Rejections);
        else
            Assert.Equal(new ToolRejected(result.Run.Id, "original", "Tool request rejected."), Assert.Single(result.Rejections));
    }

    [Theory]
    [InlineData("model", 1, 1)]
    [InlineData("tool", 2, 1)]
    [InlineData("disabled", 1, 0)]
    [InlineData("batch", 1, 0)]
    [InlineData("text", 2, 1)]
    [InlineData("repeat", 2, 1)]
    public async Task LimitsAcrossRoundsAndNoReplay(string scenario, int models, int calls)
    {
        var first = scenario == "batch" ? Round(Call("1"), Call("2")) : Round(new TextContent("abc"), Call("1"));
        var second = scenario switch
        {
            "text" => Answer("de"),
            "repeat" => Round(Call("1")),
            _ => Round(Call("2"))
        };
        using var model = new ScriptedChatClient(first, second);
        var limits = new RunLimits(maxModelCalls: scenario == "model" ? 1 : 3,
            maxToolCalls: scenario == "disabled" ? 0 : 1, maxResponseChars: 4);
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var result = await runner.RunAsync(new("id", "", model, [_tool], limits), thread.Id, "ask", Token);
        Assert.Equal(scenario == "repeat" ? RunFailure.Model : RunFailure.Limit, result.Run.Failure);
        Assert.Equal(models, model.Requests.Length);
        Assert.Equal(models, result.Run.ModelCalls);
        Assert.Equal(calls, result.Run.ToolCalls);
        Assert.Equal(calls, _tool.Calls.Count);
        Assert.Null((await _store.ReadAsync(thread.Id, Token)).Thread.ActiveRunId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UncertainEffectsStopDispatchAndPairRemainingCalls(bool throws)
    {
        _tool.Action = (_, _) => throws ? throw new Exception("secret") : Task.FromResult(new string('x', 65536));
        using var model = new ScriptedChatClient(Round(Call("1"), Call("2")), Round(Call("1")));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var events = await runner.StreamAsync(new("id", "", model, [_tool]), thread.Id, "ask", Token).ToListAsync(Token);
        Assert.Single(_tool.Calls);
        Assert.Single(model.Requests);
        var ended = Assert.Single(events.OfType<ToolEnded>());
        Assert.True(ended.IsError);
        Assert.Equal("1", ended.CallId);
        Assert.Equal("Tool outcome uncertain. Do not retry.", ended.Result);
        var result = Assert.IsType<RunEnded>(events[^1]).Result;
        Assert.Equal(RunStatus.Interrupted, result.Run.Status);
        var snapshot = await _store.ReadAsync(thread.Id, Token);
        Assert.Equal([InvocationStatus.Uncertain, InvocationStatus.Rejected], snapshot.Invocations.Select(i => i.Status));
        Assert.Equal(["1", "2"], snapshot.Invocations.Select(i => i.Result!.CallId));
        Assert.All(snapshot.Invocations, i => Assert.True(i.Result!.IsError));
    }

    [Theory(Timeout = 15000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CancellationHoldsLeaseUntilSettlement(bool timeout, bool cooperative)
    {
        var barrier = new ChatBarrier();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tool.Action = async (input, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            await barrier.WaitAsync(cooperative ? token : Token);
            return input;
        };
        using var model = new ScriptedChatClient(Round(Call("1"), Call("2")), Answer());
        var runner = new AgentRunner(_store);
        var agent = new AgentDefinition("id", "", model, [_tool],
            new(timeout: TimeSpan.FromSeconds(timeout ? 2 : 30)));
        var thread = await runner.CreateThreadAsync("id", Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pending = runner.RunAsync(agent, thread.Id, "ask", cancel.Token);
        try
        {
            await barrier.Entered.WaitAsync(TestContext.Current.CancellationToken);
            if (!timeout)
                await cancel.CancelAsync();
            if (!cooperative)
            {
                await cancelled.Task.WaitAsync(Token);
                Assert.False(pending.IsCompleted);
                var active = await _store.ReadAsync(thread.Id, Token);
                Assert.Equal(InvocationStatus.Executing, active.Invocations[0].Status);
                await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, thread.Id, "busy", Token));
                var other = await runner.CreateThreadAsync("id", Token);
                Assert.Equal(RunStatus.Completed, (await runner.RunAsync(agent, other.Id, "ok", Token)).Run.Status);
            }
            else
            {
                // Cooperative settlement must not require releasing the gate.
                await pending.WaitAsync(Token);
            }
        }
        finally { barrier.Release(); }

        var result = await pending.WaitAsync(Token);
        Assert.Equal(timeout ? RunStatus.Failed : RunStatus.Cancelled, result.Run.Status);
        Assert.Equal(timeout ? RunFailure.Timeout : null, result.Run.Failure);
        Assert.Single(_tool.Calls);
        Assert.Equal(1, result.Run.ModelCalls);
        var snapshot = await _store.ReadAsync(thread.Id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal([InvocationStatus.Uncertain, InvocationStatus.Rejected], snapshot.Invocations.Select(i => i.Status));
        Assert.Equal(snapshot.Messages.Skip(1), result.Messages);
    }

    [Fact]
    public async Task SuccessiveRoundsPreserveAllPairsAtExactLimits()
    {
        using var model = new ScriptedChatClient(Round(Call("one")), Round(Call("two")), Answer());
        var agent = new AgentDefinition("id", "", model, [_tool], new(3, 2, maxResponseChars: 4));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "ask", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(3, result.Run.ModelCalls);
        Assert.Equal(["one", "two"], _tool.Calls.Select(c => c.CallId));
        Assert.Equal([2, 4, 6], model.Requests.Select(r => r.Messages.Length));
        Assert.Equal(["one", "two"], model.Requests[^1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.CallId));
        Assert.Equal(5, result.Messages.Length);
    }

    private sealed class CancelAtCheckpoint(IAgentStore store, CancellationTokenSource cancel) : IAgentStore
    {
        public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken token) =>
            store.CreateThreadAsync(agentId, token);

        public ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken token) =>
            store.ReadAsync(threadId, token);

        public ValueTask<AgentThread> StartRunAsync(Run run, long revision, CancellationToken token) =>
            store.StartRunAsync(run, revision, token);

        public ValueTask<AgentThread> CommitAsync(Run run, long revision,
            ImmutableArray<AgentMessage> messages, CancellationToken token) =>
            store.CommitAsync(run, revision, messages, token);

        public async ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long revision,
            string callId, CancellationToken token)
        {
            var lease = await store.BeginToolAsync(threadId, runId, revision, callId, token);
            await cancel.CancelAsync();
            return lease;
        }
    }

    [Fact]
    public async Task CancellationAfterExecutingCheckpointSkipsDispatchAndSettlesUncertain()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var model = new ScriptedChatClient(Round(Call("boundary")));
        var runner = new AgentRunner(new CancelAtCheckpoint(_store, cancel));
        var thread = await runner.CreateThreadAsync("id", Token);
        var events = await runner.StreamAsync(new("id", "", model, [_tool]), thread.Id, "ask", cancel.Token)
            .ToListAsync(Token);
        Assert.Empty(_tool.Calls);
        var terminal = Assert.IsType<RunEnded>(events[^1]);
        Assert.Equal(RunStatus.Cancelled, terminal.Result.Run.Status);
        var start = Assert.Single(events.OfType<ToolStarted>());
        Assert.Equal((terminal.RunId, "boundary", "echo"), (start.RunId, start.CallId, start.Name));
        Assert.False(await start.Dispatched);
        var snapshot = await _store.ReadAsync(thread.Id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        var invocation = Assert.Single(snapshot.Invocations);
        Assert.Equal(InvocationStatus.Uncertain, invocation.Status);
        var end = Assert.Single(events.OfType<ToolEnded>());
        Assert.Equal(new ToolEnded(terminal.RunId, "boundary", invocation.Result!.Text, true), end);
        Assert.True(events.IndexOf(start) < events.IndexOf(end));
    }

    [Fact(Timeout = 10000)]
    public async Task StartIsObservableWhileSynchronousToolHasNotReturned()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _tool.Action = (input, _) =>
        {
            entered.SetResult();
            // Deliberately block before returning a task, like a synchronous native API.
            release.Wait(token);
            return Task.FromResult(input);
        };

        using var model = new ScriptedChatClient(Round(Call("sync")), Answer());
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", token);
        var stream = runner.StreamAsync(new("id", "", model, [_tool]), thread.Id, "ask", token);
        await using var events = stream.GetAsyncEnumerator(token);
        Assert.True(await events.MoveNextAsync());
        var id = Assert.IsType<RunStarted>(events.Current).RunId;
        try
        {
            Assert.True(await events.MoveNextAsync());
            Assert.IsType<MessageStarted>(events.Current);
            Assert.True(await events.MoveNextAsync());
            Assert.IsType<MessageEnded>(events.Current);
            Assert.True(await events.MoveNextAsync());
            var start = Assert.IsType<ToolStarted>(events.Current);
            Assert.Equal((id, "sync", "echo"), (start.RunId, start.CallId, start.Name));
            Assert.True(await start.Dispatched.WaitAsync(token));
            await entered.Task.WaitAsync(token);
            var active = await _store.ReadAsync(thread.Id, token);
            Assert.Equal(id, active.Thread.ActiveRunId);
            Assert.Equal(InvocationStatus.Executing, Assert.Single(active.Invocations).Status);
        }
        finally { release.Set(); }

        Assert.True(await events.MoveNextAsync());
        Assert.Equal(new ToolEnded(id, "sync", "\"sync\"", false), events.Current);
        var settled = await _store.ReadAsync(thread.Id, token);
        Assert.Equal(InvocationStatus.Succeeded, Assert.Single(settled.Invocations).Status);
        AgentEvent? last = null;
        while (await events.MoveNextAsync())
            last = events.Current;
        Assert.Equal(RunStatus.Completed, Assert.IsType<RunEnded>(last).Result.Run.Status);
        Assert.Single(_tool.Calls);
    }

    [Fact(Timeout = 10000)]
    public async Task EarlyDisposalCancelsAndWaitsForOutstandingTool()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new ChatBarrier();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tool.Action = async (input, stop) =>
        {
            using var registration = stop.Register(() => cancelled.TrySetResult());
            await gate.WaitAsync(token);
            return input;
        };
        using var model = new ScriptedChatClient(Round(Call("call")));
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", token);
        var stream = runner.StreamAsync(new("id", "", model, [_tool]), thread.Id, "ask", token);
        var events = stream.GetAsyncEnumerator(token);
        while (await events.MoveNextAsync() && events.Current is not ToolStarted) { }
        await gate.Entered.WaitAsync(token);
        var disposing = events.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(token);
            Assert.False(disposing.IsCompleted);
            Assert.NotNull((await _store.ReadAsync(thread.Id, token)).Thread.ActiveRunId);
        }
        finally { gate.Release(); }
        await disposing.WaitAsync(token);
        var snapshot = await _store.ReadAsync(thread.Id, token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(RunStatus.Cancelled, Assert.Single(snapshot.Runs).Status);
        Assert.Equal(InvocationStatus.Uncertain, Assert.Single(snapshot.Invocations).Status);
        Assert.Single(_tool.Calls);
    }

    [Fact]
    public async Task NoImplicitToolsEvenWhenRequested()
    {
        using var model = new ScriptedChatClient(Round(Call("1", "shell")), Answer());
        var runner = new AgentRunner(_store);
        var thread = await runner.CreateThreadAsync("id", Token);
        var result = await runner.RunAsync(new("id", "", model), thread.Id, "ask", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.All(model.Requests, request => Assert.Null(request.Options?.Tools));
        var denied = Assert.Single((await _store.ReadAsync(thread.Id, Token)).Invocations);
        Assert.Equal(InvocationStatus.Rejected, denied.Status);
        Assert.Equal("1", denied.Result!.CallId);
        Assert.True(denied.Result.IsError);
    }
}
