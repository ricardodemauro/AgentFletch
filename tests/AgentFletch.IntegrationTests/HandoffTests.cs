using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Text.Json;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class HandoffTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly IHandoffStore _memory = new InMemoryAgentStore();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);
    private async Task<IHandoffStore> Store(bool sqlite) =>
        sqlite ? await SqliteAgentStore.OpenAsync(_folder.FullName, Token) : _memory;

    private const string Push = "transfer_to_agent", Pop = "return_to_agent";
    private static readonly HandoffRoute Route = new("a", "b");
    private static Dictionary<string, object?> Args(string? target = "b", int? count = null, string objective = "review")
    {
        Dictionary<string, object?> result = new()
        {
            ["brief"] = new { objective, relevantContext = "context", priorDecisions = "none", constraints = "local", expectedResult = "report" }
        };
        if (target != null)
            result["targetId"] = target;
        if (count != null)
            result["historyExchanges"] = count;
        return result;
    }

    private static ChatScript Call(string? target = "b", int? count = null, string objective = "review",
        ChatBarrier? gate = null) => Calls(gate, new FunctionCallContent("call-" + target, target == null ? Pop : Push, Args(target, count, objective)));

    private static ChatScript Calls(ChatBarrier? gate, params FunctionCallContent[] calls) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [.. calls]) { FinishReason = ChatFinishReason.ToolCalls }], gate);

    private static ChatScript Say(string text, ChatBarrier? gate = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }], gate);

    private static AgentRegistry Registry(AgentDefinition a, AgentDefinition b) =>
        new([new(a, ["b"]), new(b)]);

    private static string[] Text(ChatRequest request) => [.. request.Messages.Select(m => m.Text)];
    private static string[] Tools(ChatRequest request) => [.. request.Options?.Tools?.Select(t => t.Name) ?? []];

    private static async Task<List<AgentEvent>> Read(IAsyncEnumerable<AgentEvent> stream)
    {
        List<AgentEvent> events = [];
        await foreach (var item in stream)
            events.Add(item);
        return events;
    }

    private static async Task<Guid> Publish(AgentRunner runner, AgentDefinition agent, Guid id)
    {
        await foreach (var item in runner.StreamAsync(agent, id, "transfer", Token))
            if (item is RunEnded ended)
                return Assert.IsType<HandoffChange>(ended.Result.Handoff).RunId;
        throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedTargetCannotSelectReplacementCharacterAgent(bool sqlite)
    {
        var store = await Store(sqlite);
        const string replacement = "agent-\uFFFD", supplementary = "agent-\U0001F600";
        // Keep the call ID valid and supply the original CLR string, before any JSON conversion.
        static ChatScript Proposal(string target, string objective = "review") =>
            Calls(null, new FunctionCallContent("valid-id", Push, Args(target, objective: objective)));
        using var lead = new ScriptedChatClient(Proposal("agent-\ud800"), Proposal("agent-\udfff"),
            Proposal(replacement, "brief-\ud800"), Proposal(replacement), Proposal(supplementary));
        using var literal = new ScriptedChatClient(Say("literal"));
        using var emoji = new ScriptedChatClient(Say("supplementary"));
        var a = new AgentDefinition("a", "", lead);
        var registry = new AgentRegistry([new(a, [replacement, supplementary]),
            new(new(replacement, "", literal)), new(new(supplementary, "", emoji))]);
        var runner = new AgentRunner(store, registry, [new("a", replacement), new("a", supplementary)]);
        for (int i = 0; i < 3; i++)
        {
            var id = (await runner.CreateThreadAsync("a", Token)).Id;
            var result = await runner.RunAsync(a, id, "go", Token);
            Assert.Equal(RunFailure.Model, result.Run.Failure);
            Assert.Equal("valid-id", Assert.Single(result.Rejections).CallId);
            var state = await store.ReadAsync(id, Token);
            Assert.Equal("a", state.Thread.AgentId);
            Assert.Null(state.Thread.ActiveRunId);
            Assert.Empty(state.Invocations);
            Assert.Empty(state.Handoffs!.Changes);
            Assert.Empty(literal.Requests);
            Assert.Empty(emoji.Requests);
        }
        foreach (string target in new[] { replacement, supplementary })
        {
            var id = (await runner.CreateThreadAsync("a", Token)).Id;
            Assert.Equal(RunStatus.Completed, (await runner.RunAsync(a, id, "go", Token)).Run.Status);
            Assert.Equal(target, (await store.ReadAsync(id, Token)).Thread.AgentId);
        }
        Assert.Single(literal.Requests);
        Assert.Single(emoji.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EscapedUnpairedSurrogateInRewriteCannotSwitch(bool sqlite)
    {
        var store = await Store(sqlite);
        const string replacement = "agent-\uFFFD";
        using var lead = new ScriptedChatClient(Call(replacement), Say("rejected"));
        using var target = new ScriptedChatClient(Say("unexpected"));
        var a = new AgentDefinition("a", "", lead, middleware: new(tool: [(ctx, next, _) =>
        {
            var json = ctx.Call.Arguments.GetRawText().Replace(@"\uFFFD", @"\uD800", StringComparison.OrdinalIgnoreCase);
            next(JsonElement.Parse(json));
            return default;
        }]));
        var registry = new AgentRegistry([new(a, [replacement]), new(new(replacement, "", target))]);
        var runner = new AgentRunner(store, registry, [new("a", replacement)]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        await runner.RunAsync(a, id, "go", Token);
        var state = await store.ReadAsync(id, Token);
        Assert.Equal("a", state.Thread.AgentId);
        Assert.Equal(InvocationStatus.Rejected, Assert.Single(state.Invocations).Status);
        Assert.Empty(target.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateRoundTrip(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Say("old"), Say("one"), Say("two"), Call(), Say("done"));
        using var reviewer = new ScriptedChatClient(Call(null, objective: "findings"));
        var a = new AgentDefinition("a", "private-a", lead);
        var b = new AgentDefinition("b", "private-b", reviewer);
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        foreach (var text in new[] { "excluded", "first", "second" })
            await runner.RunAsync(a, id, text, Token);
        var events = await Read(runner.StreamAsync(a, id, "live", Token));
        var ends = events.OfType<RunEnded>().ToArray();
        Assert.Equal(3, ends.Length);
        Assert.All(ends, e => Assert.Equal(RunStatus.Completed, e.Result.Run.Status));
        Assert.Equal(new[] { "b", "a", null }, ends.Select(e => e.Result.Handoff?.ToId));
        Assert.Equal(ends.SelectMany(e => new[] { e.RunId, e.RunId }),
            events.Where(e => e is RunStarted or RunEnded).Select(e => e.RunId));
        Assert.Equal(5, events.OfType<MessageEnded>().Count());
        var state = await store.ReadAsync(id, Token);
        Assert.Equal("a", state.Thread.AgentId);
        Assert.Null(state.Thread.ActiveRunId);
        Assert.Null(state.Handoffs!.Pending);
        Assert.Equal(4, state.Messages.Count(m => m.Role == MessageRole.User));
        Assert.Equal(ends[0].RunId, ends[1].Result.Run.ContinuationOf);
        Assert.Equal(ends[1].RunId, ends[2].Result.Run.ContinuationOf);
        var request = Assert.Single(reviewer.Requests);
        Assert.Equal([b.SystemInstructions, "first", "one", "second", "two", "Handoff brief\n" + state.Runs[^2].Input], Text(request));
        Assert.Equal([Pop], Tools(request));
        Assert.Equal([Push], Tools(lead.Requests[^1]));
        Assert.Contains("findings", Text(lead.Requests[^1])[^1]);
        Assert.All(lead.Requests, r => Assert.Equal(a.SystemInstructions, Assert.Single(r.Messages, m => m.Role == ChatRole.System).Text));
        Assert.Empty(await Read(runner.ResumeHandoffAsync(id, ends[0].RunId, Token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentRunner(store).RunAsync(a, id, "bypass", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PiDispatcher(store, a, new("api", "provider", "model")).AttachAsync(id, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastQueuedRunStillAdmitsRecipientAndRoutesRealSteering(bool sqlite)
    {
        var start = new ChatBarrier();
        var response = new ChatBarrier();
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Say("answer", start), Call(), Say("back"));
        using var reviewer = new ScriptedChatClient(Say("draft", response), Say("revised"), Call(null));
        using var unused = new ScriptedChatClient();
        var a = new AgentDefinition("a", "", lead, limits: new(maxQueuedRuns: 1));
        List<RunContext> identities = [];
        var b = new AgentDefinition("b", "", unused, middleware: new(
            run: [(ctx, next, _) => { identities.Add(ctx); next(); return default; }],
            model: [(ctx, next, _) => { next(reviewer); return default; }]));
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var running = runner.RunAsync(a, id, "start", Token);
        await start.Entered.WaitAsync(Token);
        await runner.EnqueueAsync(a, id, QueuedInputKind.FollowUp, "go", cancellationToken: Token);
        start.Release();
        await response.Entered.WaitAsync(Token);
        Assert.Equal("b", (await store.ReadAsync(id, Token)).Thread.AgentId);
        await runner.EnqueueAsync(b, id, QueuedInputKind.Steering, "specialist-only", cancellationToken: Token);
        response.Release();
        var last = await running;
        Assert.Equal(RunStatus.Completed, last.Run.Status);
        Assert.NotNull(last.Run.ContinuationOf);
        Assert.Equal(last.Run.ContinuationOf, identities[0].ContinuationOf);
        Assert.Equal(last.Run.Input, identities[0].Input);
        Assert.Null(identities[1].ContinuationOf);
        Assert.Equal("specialist-only", Text(reviewer.Requests[^1])[^1]);
        Assert.Empty(unused.Requests);
        await runner.RunAsync(b, id, "finish privately", Token);
        Assert.DoesNotContain("specialist-only", Text(lead.Requests[^1]));
        Assert.DoesNotContain("finish privately", Text(lead.Requests[^1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedBriefNeverReappears(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Say("restricted answer"), Call(objective: "forbidden"));
        using var reviewer = new ScriptedChatClient(Say("reply"));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer, middleware: new(run: [(ctx, next, _) =>
        {
            if (ctx.ContinuationOf == null)
                next();
            return default;
        }]));
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        await runner.RunAsync(a, id, "restricted question", Token);
        var denied = await runner.RunAsync(a, id, "go", Token);
        Assert.Equal(RunFailure.Rejected, denied.Run.Failure);
        Assert.Empty(reviewer.Requests);
        await runner.RunAsync(b, id, "real prompt", Token);
        Assert.Equal([b.SystemInstructions, "real prompt"], Text(Assert.Single(reviewer.Requests)));
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveAutomaticStartRacesTwoExplicitResumes(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call(), Say("done"));
        using var reviewer = new ScriptedChatClient(Call(null));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer);
        var registry = Registry(a, b);
        var runner = new AgentRunner(store, registry, [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        await using var stream = runner.StreamAsync(a, id, "go", Token).GetAsyncEnumerator(Token);
        while (await stream.MoveNextAsync() && stream.Current is not RunEnded) { }
        var end = Assert.IsType<RunEnded>(stream.Current);
        var state = await store.ReadAsync(id, Token);
        Assert.Null(state.Thread.ActiveRunId);
        Assert.Equal(end.RunId, state.Handoffs!.Pending!.RunId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(b, id, "busy", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(runner.DrainAsync(b, id, Token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryCommitHandoffAsync(end.Result.Run,
            state.Thread.Revision, end.Result.Handoff!, Token).AsTask());
        using var barrier = new Barrier(3);
        var token = TestContext.Current.CancellationToken;
        Task<List<AgentEvent>> Race(AgentRunner? other) => Task.Run(async () =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10), token))
                throw new TimeoutException();
            if (other != null)
                return await Read(other.ResumeHandoffAsync(id, end.RunId, token));
            List<AgentEvent> observed = [];
            try
            {
                while (await stream.MoveNextAsync())
                    observed.Add(stream.Current);
                Assert.NotEmpty(observed);
            }
            catch (InvalidOperationException error)
            {
                Assert.Contains("Another consumer", error.Message);
                Assert.Empty(observed);
            }
            return observed;
        }, token);
        var left = new AgentRunner(await Store(sqlite), registry, [Route]);
        var right = new AgentRunner(await Store(sqlite), registry, [Route]);
        var consumers = await Task.WhenAll(Race(null), Race(left), Race(right));
        var winner = Assert.Single(consumers, c => c.Count > 0);
        Assert.Equal(2, winner.OfType<RunStarted>().Count());
        Assert.Equal(2, winner.OfType<RunEnded>().Count());
        Assert.Single(reviewer.Requests);
        Assert.Equal(3, (await store.ReadAsync(id, Token)).Runs.Length);
        Assert.Empty(await Read(right.ResumeHandoffAsync(id, end.RunId, Token)));
        Assert.Null(await store.TryStartContinuationAsync(id, end.RunId, state.Thread.Revision, Token));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task FrozenHistoryNeverExpandsOnReopen(bool sqlite, int? requested)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Say("one"), Say("two"), Call(count: requested));
        using var reviewer = new ScriptedChatClient(Say("received"));
        var a = new AgentDefinition("a", "", lead);
        var registry = Registry(a, new("b", "", reviewer));
        var runner = new AgentRunner(store, registry, [new("a", "b", 2, 1)]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        await runner.RunAsync(a, id, "first", Token);
        await runner.RunAsync(a, id, "second", Token);
        var source = await Publish(runner, a, id);
        var reopened = await Store(sqlite);
        var removed = new AgentRunner(reopened, registry, []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(removed.ResumeHandoffAsync(id, source, Token)));
        if (requested != 0)
        {
            var revoked = new AgentRunner(reopened, registry, [new("a", "b", 0)]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Read(revoked.ResumeHandoffAsync(id, source, Token)));
        }
        Assert.Empty(reviewer.Requests);
        var enlarged = new AgentRunner(reopened, registry, [new("a", "b", 8, 8)]);
        await Read(enlarged.ResumeHandoffAsync(id, source, Token));
        var texts = Text(Assert.Single(reviewer.Requests));
        Assert.Equal(2 * (requested ?? 1) + 2, texts.Length);
        Assert.Equal(requested == 2, texts.Contains("first"));
        Assert.Equal(requested != 0, texts.Contains("second"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservationAdmissionEndsAtFirstClaim(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call(), Say("done"));
        using var reviewer = new ScriptedChatClient(Call(null));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer);
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var source = await Publish(runner, a, id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Read(runner.ResumeHandoffAsync(id, source, Token, new CancellationToken(true))));
        Assert.Equal(source, (await store.ReadAsync(id, Token)).Handoffs!.Pending!.RunId);

        using var admission = new CancellationTokenSource();
        await foreach (var item in runner.ResumeHandoffAsync(id, source, Token, admission.Token))
            if (item is RunStarted)
                await admission.CancelAsync();
        var state = await store.ReadAsync(id, Token);
        Assert.Equal("a", state.Thread.AgentId);
        Assert.Equal(3, state.Runs.Length);
        Assert.All(state.Runs, run => Assert.Equal(RunStatus.Completed, run.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedGapAndEmptyRecipientRunPreserveOwner(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call());
        using var reviewer = new ScriptedChatClient(Say("fresh"));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer);
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var stream = runner.StreamAsync(a, id, "go", stop.Token).GetAsyncEnumerator(Token);
        while (await stream.MoveNextAsync() && stream.Current is not RunEnded) { }
        var source = Assert.IsType<RunEnded>(stream.Current).RunId;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
        var pending = await store.ReadAsync(id, Token);
        Assert.Equal("b", pending.Thread.AgentId);
        Assert.Equal(source, pending.Handoffs!.Pending!.RunId);
        await using (var resumed = runner.ResumeHandoffAsync(id, source, Token).GetAsyncEnumerator(Token))
        {
            Assert.True(await resumed.MoveNextAsync());
            Assert.IsType<RunStarted>(resumed.Current);
        }
        var cancelled = await store.ReadAsync(id, Token);
        Assert.Equal(RunStatus.Cancelled, cancelled.Runs[^1].Status);
        Assert.Equal(pending.Messages.Length, cancelled.Messages.Length);
        Assert.Null(cancelled.Handoffs!.Pending);
        Assert.Empty(await Read(runner.ResumeHandoffAsync(id, source, Token)));
        await runner.RunAsync(b, id, "later", Token);
        Assert.Equal([b.SystemInstructions, "later"], Text(Assert.Single(reviewer.Requests)));
    }

    [Theory(Timeout = 30000)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PendingHumanInputBlocksPublicationUnlessCleared(bool sqlite, bool clear)
    {
        var store = await Store(sqlite);
        var gate = new ChatBarrier();
        using var lead = new ScriptedChatClient(Call(gate: gate), Say("drained"));
        using var reviewer = new ScriptedChatClient(Say("received"));
        var a = new AgentDefinition("a", "", lead);
        var runner = new AgentRunner(store, Registry(a, new("b", "", reviewer)), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var running = runner.RunAsync(a, id, "start", Token);
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var queued = await runner.EnqueueAsync(a, id, QueuedInputKind.Steering, "private", cancellationToken: Token);
        if (clear)
            Assert.Equal(queued, Assert.Single(await runner.ClearQueueAsync(id, Token)));
        gate.Release();
        var last = await running;
        var state = await store.ReadAsync(id, Token);
        if (clear)
        {
            Assert.Equal("b", state.Thread.AgentId);
            Assert.DoesNotContain("private", Text(Assert.Single(reviewer.Requests)));
            return;
        }
        Assert.Equal(RunFailure.Rejected, last.Run.Failure);
        Assert.Equal("a", state.Thread.AgentId);
        Assert.Empty(state.Handoffs!.Changes);
        Assert.Equal(queued, Assert.Single(state.PendingInputs));
        Assert.Empty(reviewer.Requests);
        await Read(runner.DrainAsync(a, id, Token));
        Assert.Equal("private", Text(lead.Requests[^1])[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NestedCycleRejectedAndCapSurvivesResume(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call(), Call(), Say("cap"));
        using var reviewer = new ScriptedChatClient(Call("a"), Call("c"), Call(null));
        using var specialist = new ScriptedChatClient(Call(null));
        var a = new AgentDefinition("a", "", lead);
        var registry = new AgentRegistry([new(a, ["b"]), new(new("b", "", reviewer), ["a", "c"]), new(new("c", "", specialist))]);
        HandoffRoute[] routes = [Route, new("b", "a"), new("b", "c")];
        var runner = new AgentRunner(store, registry, routes, maxDepth: 2, maxSwitchesPerEpisode: 4);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var source = await Publish(runner, a, id);
        var resumed = new AgentRunner(await Store(sqlite), registry, routes, maxDepth: 2);
        var events = await Read(resumed.ResumeHandoffAsync(id, source, Token));
        var state = await store.ReadAsync(id, Token);
        Assert.Equal(["b", "c", "b", "a"], state.Handoffs!.Changes.Select(c => c.ToId));
        Assert.Equal([3, 2, 1, 0], state.Handoffs.Changes.Select(c => c.RemainingSwitches));
        Assert.Equal(4, events.OfType<RunEnded>().Count());
        Assert.Equal([Pop], Tools(Assert.Single(specialist.Requests)));
        Assert.Empty(Tools(lead.Requests[^1]));
        Assert.Equal(2, state.Invocations.Count(c => c.Status == InvocationStatus.Rejected));
        Assert.Empty(await Read(resumed.ResumeHandoffAsync(id, source, Token)));
    }

    private sealed class Probe(ChatBarrier? gate = null) : ITool<string, string>
    {
        public int Count { get; private set; }
        public string Name => "probe";
        public string Description => "Local effect";
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Count++;
            if (gate != null)
                await gate.WaitAsync(CancellationToken.None);
            return "sensitive-tool-output";
        }
    }

    private static FunctionCallContent Effect => new("effect", "probe", new Dictionary<string, object?> { ["input"] = "data" });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsUnauthorizedRewrittenMalformedAndMixedControls(bool sqlite)
    {
        var store = await Store(sqlite);
        var probe = new Probe();
        using var lead = new ScriptedChatClient(Call("B"), Call(null), Call(count: 3), Calls(null, new FunctionCallContent("blank", Push, Args(objective: " "))),
            Calls(null, Effect, new FunctionCallContent("mixed", Push, Args())),
            Calls(null, new FunctionCallContent("rewrite", Push, Args())),
            Calls(null, new FunctionCallContent("policy", Push, Args())), Say("safe"));
        using var reviewer = new ScriptedChatClient();
        var a = new AgentDefinition("a", "", lead, [probe], allowTool: (_, c) => c.CallId != "policy",
            middleware: new(tool: [(context, next, _) =>
            {
                next(context.Call.CallId == "rewrite" ? JsonSerializer.SerializeToElement(Args("unknown")) : null);
                return default;
            }]));
        var runner = new AgentRunner(store, Registry(a, new("b", "", reviewer)), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var result = await runner.RunAsync(a, id, "start", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        var state = await store.ReadAsync(id, Token);
        Assert.Empty(state.Handoffs!.Changes);
        Assert.Equal(8, state.Invocations.Length);
        Assert.All(state.Invocations, i =>
        {
            Assert.Equal(InvocationStatus.Rejected, i.Status);
            Assert.Equal(i.Call.CallId, i.Result!.CallId);
        });
        Assert.Equal(0, probe.Count);
        Assert.Empty(reviewer.Requests);
    }

    [Theory(Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortDuringRecipientEffectQuarantinesAndPausesQueue(bool sqlite)
    {
        var store = await Store(sqlite);
        var gate = new ChatBarrier();
        var probe = new Probe(gate);
        using var lead = new ScriptedChatClient(Call());
        using var reviewer = new ScriptedChatClient(Calls(null, Effect), Say("drained"));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer, [probe]);
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = runner.RunAsync(a, id, "start", stop.Token);
        try
        {
            await gate.Entered.WaitAsync(Token);
            await runner.EnqueueAsync(b, id, QueuedInputKind.FollowUp, "held", cancellationToken: Token);
            await stop.CancelAsync();
            Assert.False(running.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(b, id, "busy", Token));
            Assert.Equal(InvocationStatus.Executing, (await store.ReadAsync(id, Token)).Invocations[^1].Status);
        }
        finally { gate.Release(); }
        var result = await running;
        Assert.Equal(RunStatus.Cancelled, result.Run.Status);
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Equal("b", snapshot.Thread.AgentId);
        Assert.Equal(InvocationStatus.Uncertain, snapshot.Invocations[^1].Status);
        Assert.Equal("held", Assert.Single(snapshot.PendingInputs).Text);
        Assert.Empty(await Read(runner.ResumeHandoffAsync(id, result.Run.ContinuationOf!.Value, Token)));
        await Read(runner.DrainAsync(b, id, Token));
        Assert.Equal(1, probe.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectionSkipsToolRunsAndCountsSteeredExchanges(bool sqlite)
    {
        var store = await Store(sqlite);
        var gate = new ChatBarrier();
        using var lead = new ScriptedChatClient(Say("first", gate), Say("second"), Calls(null, Effect), Say("tool turn"), Call());
        using var reviewer = new ScriptedChatClient(Say("ok"));
        var a = new AgentDefinition("a", "", lead, [new Probe()]);
        var runner = new AgentRunner(store, Registry(a, new("b", "", reviewer)), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var running = runner.RunAsync(a, id, "one", Token);
        await gate.Entered.WaitAsync(Token);
        await runner.EnqueueAsync(a, id, QueuedInputKind.Steering, "two", cancellationToken: Token);
        gate.Release();
        await running;
        await runner.RunAsync(a, id, "secret", Token);
        await runner.RunAsync(a, id, "transfer", Token);
        var request = Assert.Single(reviewer.Requests);
        Assert.Equal([new AgentIdentity("b", "b").Compose(""), "one", "first", "two", "second"], Text(request)[..^1]);
        Assert.Equal([Pop], Tools(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecipientContextAndRunCallbackFailureBlockSwitch(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call(), Say("rejected"), Call());
        using var reviewer = new ScriptedChatClient();
        var a = new AgentDefinition("a", "", lead, middleware: new(run: [(ctx, next, _) =>
        {
            next(ctx.Input == "fault" ? (_, _) => throw new InvalidOperationException() : null);
            return default;
        }]));
        var runner = new AgentRunner(store, Registry(a, new("b", "😀", reviewer, limits: new(maxContextBytes: 4))), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        await runner.RunAsync(a, id, "oversize", Token);
        Assert.Equal(InvocationStatus.Rejected, Assert.Single((await store.ReadAsync(id, Token)).Invocations).Status);
        runner = new AgentRunner(store, Registry(a, new("b", "", reviewer)), [Route]);
        var result = await runner.RunAsync(a, id, "fault", Token);
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Empty((await store.ReadAsync(id, Token)).Handoffs!.Changes);
        Assert.Empty(reviewer.Requests);
    }

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(_folder.FullName, "agentfletch.db"),
        Pooling = false,
        ForeignKeys = true
    }.ToString();

    private void Execute(string sql)
    {
        using var db = new SqliteConnection(ConnectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task UpgradePreservesV1MessagesQueueAndRunOrder()
    {
        var file = Path.Combine(_folder.FullName, "agentfletch.db");
        using (File.Create(file)) { }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var id = Guid.NewGuid();
        var run = Guid.NewGuid();
        using (var db = new DbContext(new DbContextOptionsBuilder().UseSqlite(ConnectionString).Options))
        {
            var initial = new Storage.Sqlite.Migrations.InitialStore();
            var history = db.GetService<IHistoryRepository>();
            Execute(history.GetCreateScript());
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(initial.UpOperations, initial.TargetModel))
                Execute(command.CommandText);
            Execute(history.GetInsertScript(new("20261225210336_InitialStore", ProductInfo.GetVersion())));
            Execute($$"""
                INSERT INTO Threads VALUES ('{{id.ToString().ToUpperInvariant()}}','a',CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,2,NULL);
                INSERT INTO Runs SELECT '{{run.ToString().ToUpperInvariant()}}',Id,0,'original',2,1,0,NULL,2,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP FROM Threads;
                INSERT INTO Messages SELECT ThreadId,0,Id,CURRENT_TIMESTAMP,0,'[{"Kind":"text","Text":"original","Error":false}]' FROM Runs;
                INSERT INTO QueuedInputs SELECT Id,0,1,'pending',NULL,'Pending' FROM Threads;
                """);
        }
        var store = await Store(true);
        var snapshot = await store.ReadAsync(id, Token);
        Assert.Null(snapshot.Handoffs);
        Assert.Equal(run, Assert.Single(snapshot.Runs).Id);
        Assert.Equal("original", Assert.IsType<TextBlock>(Assert.Single(snapshot.Messages).Content[0]).Text);
        Assert.Equal("pending", Assert.Single(snapshot.PendingInputs).Text);
        using var client = new ScriptedChatClient(Say("next"));
        await Read(new AgentRunner(store).DrainAsync(new("a", "", client), id, Token));
        Assert.Equal([new AgentIdentity("a", "a").Compose(""), "original", "pending"], Text(Assert.Single(client.Requests)));
    }

    [Fact]
    public async Task SqliteRollsBackFailedPublicationAndRejectsTampering()
    {
        var store = await Store(true);
        using var lead = new ScriptedChatClient(Call(), Say("text"), Call(count: 0));
        using var reviewer = new ScriptedChatClient();
        var a = new AgentDefinition("a", "", lead);
        var runner = new AgentRunner(store, Registry(a, new("b", "", reviewer)), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        Execute("CREATE TRIGGER stop AFTER INSERT ON Handoffs BEGIN SELECT RAISE(ABORT,'test'); END");
        var observed = new List<AgentEvent>();
        await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            await foreach (var item in runner.StreamAsync(a, id, "go", Token))
                observed.Add(item);
        });
        Assert.Empty(observed.OfType<RunEnded>());
        var before = await store.ReadAsync(id, Token);
        Assert.Equal("a", before.Thread.AgentId);
        Assert.Empty(before.Handoffs!.Changes);
        Assert.Equal(before.Runs[^1].Id, before.Thread.ActiveRunId);
        Execute("DROP TRIGGER stop");
        await store.CommitAsync(before.Runs[^1] with { Status = RunStatus.Interrupted }, before.Thread.Revision, [], Token);
        await runner.RunAsync(a, id, "private", Token);
        await Publish(runner, a, id);
        Execute("UPDATE Handoffs SET Ordinals = '[3]'");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(id, Token).AsTask());
        Assert.Empty(reviewer.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevalidateExplicitCountEvenWithNoEligiblePairs(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call(count: 2));
        using var reviewer = new ScriptedChatClient(Say("received"));
        var a = new AgentDefinition("a", "", lead);
        var registry = Registry(a, new("b", "", reviewer));
        var runner = new AgentRunner(store, registry, [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var source = await Publish(runner, a, id);
        var pending = (await store.ReadAsync(id, Token)).Handoffs!.Pending!;
        Assert.Empty(pending.SharedUserOrdinals);
        var restricted = new AgentRunner(await Store(sqlite), registry, [new("a", "b", 1)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(restricted.ResumeHandoffAsync(id, source, Token)));
        Assert.Empty(reviewer.Requests);
        await Read(runner.ResumeHandoffAsync(id, source, Token));
        Assert.Single(reviewer.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshVisitDoesNotInheritClosedFrameOrGroupedFollowUps(bool sqlite)
    {
        var store = await Store(sqlite);
        var gate = new ChatBarrier();
        using var lead = new ScriptedChatClient(Say("first", gate), Say("group"), Call(), Say("restored"), Call());
        using var reviewer = new ScriptedChatClient(Say("private"), Call(null), Say("second visit"));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer);
        var runner = new AgentRunner(store, Registry(a, b), [Route])
        { Modes = new(FollowUp: QueueMode.All) };
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var running = runner.RunAsync(a, id, "initial", Token);
        await gate.Entered.WaitAsync(Token);
        foreach (var text in new[] { "group-one", "group-two" })
            await runner.EnqueueAsync(a, id, QueuedInputKind.FollowUp, text, cancellationToken: Token);
        gate.Release();
        await running;
        await runner.RunAsync(a, id, "go", Token);
        await runner.RunAsync(b, id, "specialist private", Token);
        await runner.RunAsync(a, id, "again", Token);
        Assert.Equal([new AgentIdentity("b", "b").Compose(""), "initial", "first"], Text(reviewer.Requests[0])[..^1]);
        Assert.Equal([new AgentIdentity("b", "b").Compose(""), "initial", "first"], Text(reviewer.Requests[^1])[..^1]);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecipientDeadlineIsFreshAndFailureStaysWithRecipient(bool sqlite)
    {
        var store = await Store(sqlite);
        using var lead = new ScriptedChatClient(Call());
        using var reviewer = new ScriptedChatClient(Say("partial", new ChatBarrier()));
        var a = new AgentDefinition("a", "", lead);
        var b = new AgentDefinition("b", "", reviewer, limits: new(timeout: TimeSpan.FromMilliseconds(500)));
        var runner = new AgentRunner(store, Registry(a, b), [Route]);
        var id = (await runner.CreateThreadAsync("a", Token)).Id;
        var last = await runner.RunAsync(a, id, "start", TestContext.Current.CancellationToken);
        Assert.Equal(RunFailure.Timeout, last.Run.Failure);
        Assert.Empty(last.Messages);
        var state = await store.ReadAsync(id, Token);
        Assert.Equal("b", state.Thread.AgentId);
        Assert.Null(state.Thread.ActiveRunId);
        Assert.Null(state.Handoffs!.Pending);
        Assert.Equal(RunStatus.Completed, state.Runs[0].Status);
        Assert.Single(reviewer.Requests);
    }
}
