using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;
using System.Text.Json;
using static AgentFletch.DeliveryKind;
using static AgentFletch.DelegationStatus;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly InMemoryAgentStore _store = new();
    private AgentRunner _runner = null!;
    private AgentDefinition _parent = null!;
    private Guid _root;

    private async Task Setup(AgentDefinition parent, AgentDefinition child, AgentDefinition? nested = null,
        LinkedLimits? limits = null)
    {
        _parent = parent;
        var registry = nested == null
            ? new AgentRegistry([new(parent, ["b"]), new(child)])
            : new AgentRegistry([new(parent, ["b"]), new(child, ["c"]), new(nested)]);
        _runner = AgentRunner.CreateLinked(_store, registry,
            nested == null ? [new("a", "b", 2)] : [new("a", "b", 2), new("b", "c")], limits);
        _root = (await _runner.CreateThreadAsync("a", Token)).Id;
    }

    private static ChatScript Say(string text, ChatBarrier? gate = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop }], gate);

    private static ChatScript Call(string name, Dictionary<string, object?> args, bool mixed = false)
    {
        List<AIContent> calls = [new FunctionCallContent("call", name, args)];
        if (mixed)
            calls.Add(new FunctionCallContent("effect", "probe", new Dictionary<string, object?> { ["input"] = "value" }));
        return new([new ChatResponseUpdate(ChatRole.Assistant, calls) { FinishReason = ChatFinishReason.ToolCalls }]);
    }

    private static ChatScript Assign(bool proceed = false, string target = "b", string job = "inspect",
        int count = 0, bool mixed = false, string control = "delegate_task")
    {
        Dictionary<string, object?> args = new()
        {
            ["targetId"] = target,
            ["brief"] = new { objective = job, relevantContext = "scope", priorDecisions = "none", constraints = "local", expectedResult = "report" },
            ["historyExchanges"] = count
        };
        if (proceed)
            args.Add("continue_parent", true);
        return Call(control, args, mixed);
    }

    private static ChatScript Ask(string text = "which file?") => Call("ask_parent", new() { ["text"] = text });
    private static ChatScript Reply(Dictionary<string, object?> args) => Call("answer_child", args);

    private static void Address(Dictionary<string, object?> args, TaskDelivery question, string text = "file B")
    {
        args["taskId"] = question.TaskId.ToString();
        args["questionId"] = question.QuestionId.ToString();
        args["text"] = text;
    }

    private Task<RunResult> Prompt(string input = "go") => _runner.RunAsync(_parent, _root, input, Token);
    private ValueTask<LinkedState> State() => _runner.ReadLinkedAsync(_root, Token);
    private async Task<TaskDelivery> Next(DeliveryKind kind) =>
        Assert.Single((await State()).Eligible, d => d.Kind == kind);
    private static async Task<List<AgentEvent>> Read(IAsyncEnumerable<AgentEvent> stream)
    {
        List<AgentEvent> events = [];
        await foreach (var item in stream)
            events.Add(item);
        return events;
    }
    private Task<List<AgentEvent>> Deliver(TaskDelivery delivery) =>
        Read(_runner.DeliverAsync(_root, delivery.DeliveryId, Token));
    private async Task<Run> Step(DeliveryKind kind)
    {
        var item = await Next(kind);
        var events = await Deliver(item);
        var run = Assert.IsType<RunStarted>(events[0]).Run;
        Assert.Equal(item.DeliveryId, run.DeliveryId);
        var end = Assert.IsType<RunEnded>(events[^1]).Result.Run;
        Assert.Equal(run.Id, end.Id);
        return end;
    }

    [Fact]
    public async Task WaitQuestionAnswerAndResultUseOneReceiptPerRun()
    {
        Dictionary<string, object?> reply = [];
        using var a = new ScriptedChatClient(Assign(), Reply(reply), Say("summary"));
        using var b = new ScriptedChatClient(Ask(), Say("report B"));
        await Setup(new("a", "", a), new("b", "", b));
        var events = await Read(_runner.StreamAsync(_parent, _root, "go", Token));
        Assert.IsType<ToolEnded>(events[^3]);
        Assert.IsType<MessageEnded>(events[^2]);
        var origin = Assert.IsType<RunEnded>(events[^1]).Result.Run;
        Assert.Equal(RunStatus.Completed, origin.Status);
        Assert.Null((await _store.ReadAsync(_root, Token)).Thread.ActiveRunId);
        var link = Assert.Single((await State()).Tasks).Link;
        Assert.Equal(origin.Id, link.ParentRunId);
        Assert.Equal(_root, link.RootThreadId);
        Assert.Null(link.ParentTaskId);
        Assert.Equal(DelegationMode.Linked, link.Mode);
        var start = await Step(Start);
        Assert.Single(a.Requests);
        var q = await Next(Question);
        Address(reply, q);
        var reads = await Task.WhenAll(Deliver(q), Deliver(q));
        Assert.Single(reads.SelectMany(e => e).OfType<RunStarted>());
        var answer = await Next(Answer);
        var resumed = await Step(Answer);
        Assert.Equal(link.ChildThreadId, resumed.ThreadId);
        Assert.NotEqual(start.Id, resumed.Id);
        Assert.Empty(await Deliver(answer));
        var result = await Next(Result);
        Assert.Equal("report B", result.Outcome!.Text);
        Assert.Equal(RunStatus.Completed, (await Step(Result)).Status);
        Assert.Empty(await Deliver(result));
        Assert.Empty(await Deliver(q));
        Assert.Equal(4, (await State()).Receipts.Length);
        Assert.Empty((await State()).Pending);
        var child = await _store.ReadAsync(link.ChildThreadId, Token);
        Assert.DoesNotContain(child.Messages, m => m.Role == MessageRole.User);
        Assert.Single(b.Requests[^1].Messages, m => m.Text.Contains("Task brief"));
        Assert.Contains(b.Requests[^1].Messages, m => m.Text.Contains("which file?") && m.Text.Contains("file B"));
    }

    [Fact]
    public async Task OnlyExactQuestionResumesItsOriginalReviewer()
    {
        Dictionary<string, object?> crossed = [], exact = [], other = [];
        using var a = new ScriptedChatClient(Assign(true, job: "job A"), Assign(true, job: "job B"),
            Say("working"), Say("relay A"), Say("relay B"), Reply(crossed), Say("retry"),
            Reply(exact), Say("continued"), Say("B done"), Reply(exact), Say("spent"),
            Reply(other), Say("continued"), Say("A done"));
        using var b = new ScriptedChatClient(Ask(), Ask("which file first?"), Say("B"), Say("A"));
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        await Step(ContinueParent);
        await Step(ContinueParent);
        var starts = (await State()).Eligible.OrderBy(d => d.Position).ToArray();
        Assert.Equal(2, starts.Length);
        await using var first = _runner.DeliverAsync(_root, starts[0].DeliveryId, Token).GetAsyncEnumerator(Token);
        Assert.True(await first.MoveNextAsync());
        await Deliver(starts[1]);
        while (await first.MoveNextAsync()) { }
        var qb = await Next(Question);
        await Step(Question);
        var qa = await Next(Question);
        await Step(Question);
        Address(crossed, qa);
        crossed["questionId"] = qb.QuestionId.ToString();
        Address(exact, qb);
        Address(other, qa, "file A");
        await Prompt("ambiguous");
        Assert.Empty((await State()).Pending);
        await Prompt("B only");
        Assert.Equal(starts[1].ToThreadId, (await Next(Answer)).ToThreadId);
        await Step(Answer);
        Assert.Equal(WaitingForParent, (await State()).Tasks[0].Status);
        await Step(ContinueParent);
        await Step(Result);
        await Prompt("duplicate");
        Assert.Empty((await State()).Pending);
        await Prompt("now A");
        await Step(Answer);
        await Step(ContinueParent);
        await Step(Result);
        var tasks = (await State()).Tasks;
        Assert.Equal(["A", "B"], tasks.Select(t => t.Outcome!.Text));
        Assert.DoesNotContain(b.Requests[^1].Messages, m => m.Text.Contains("job B"));
        Assert.DoesNotContain(b.Requests[^2].Messages, m => m.Text.Contains("job A"));
        Assert.Equal(4, b.Requests.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpstreamAnswerPrecedesDeferredSiblingResult(bool proceed)
    {
        Dictionary<string, object?> upstream = [], downstream = [];
        using var a = new ScriptedChatClient(Assign(), Reply(upstream), Say("done"));
        var scripts = new List<ChatScript> { Assign(true, "c", "D"), Assign(proceed, "c", "C") };
        if (proceed)
            scripts.Add(Say("early"));
        scripts.AddRange([Ask("relay?"), Reply(downstream), Say("waiting")]);
        if (proceed)
            scripts.Add(Say("still waiting"));
        scripts.Add(Say("synthesis"));
        using var middle = new ScriptedChatClient([.. scripts]);
        using var c = new ScriptedChatClient(Ask(), Say("D done"), Say("C done"));
        await Setup(new("a", "", a), new("b", "", middle), new("c", "", c), new(MaxDepth: 2));
        await Prompt();
        await Step(Start);
        await Step(ContinueParent);
        if (proceed)
            await Step(ContinueParent);
        var children = (await State()).Tasks;
        Assert.Equal(children[0].Link.TaskId, children[1].Link.ParentTaskId);
        await Deliver((await State()).Eligible.Single(d => d.TaskId == children[2].Link.TaskId));
        Address(downstream, await Next(Question));
        await Step(Question);
        Address(upstream, await Next(Question));
        await Step(Start);
        var deferred = (await State()).Pending.Single(d => d.Kind == Result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Deliver(deferred));
        await Step(Question);
        Assert.True((await Next(Answer)).Position > deferred.Position);
        await Step(Answer);
        Assert.Equal(WaitingForChild, (await State()).Tasks[0].Status);
        Assert.Equal(deferred, await Next(Result));
        await Step(Result);
        if (proceed)
            await Step(ContinueParent);
        await Step(Answer);
        await Step(Result);
        Assert.Equal("synthesis", (await Next(Result)).Outcome!.Text);
        await Step(Result);
        Assert.Empty((await State()).Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyInputRunsUseAuthorizationAndRouting(bool deny)
    {
        using var a = new ScriptedChatClient(Assign(), Say("parent"));
        using var original = new ScriptedChatClient();
        using var routed = new ScriptedChatClient(Say("from routed client"));
        List<RunContext> contexts = [];
        List<RunContext> routes = [];
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            contexts.Add(ctx);
            if (!deny)
                next();
            return default;
        }], model: [(ctx, next, _) =>
        {
            routes.Add(ctx.Run);
            next(routed);
            return default;
        }]);
        await Setup(new("a", "", a), new("b", "", original, middleware: middleware));
        await Prompt();
        var item = await Next(Start);
        var run = await Step(Start);
        var context = Assert.Single(contexts);
        Assert.Equal(item.DeliveryId, context.DeliveryId);
        Assert.Equal(run.Input, context.Input);
        Assert.Equal(run.Id, context.RunId);
        Assert.Equal(run.ThreadId, context.ThreadId);
        Assert.Empty(original.Requests);
        Assert.Equal(deny ? 0 : 1, routed.Requests.Length);
        if (!deny)
            Assert.Same(context, Assert.Single(routes));
        var receipt = Assert.Single((await State()).Receipts);
        Assert.Equal(deny ? RunStatus.Failed : RunStatus.Completed, receipt.Status);
        Assert.Equal(deny ? RunFailure.Rejected : null, receipt.Failure);
        Assert.Empty(await Deliver(item));
        Assert.DoesNotContain((await _store.ReadAsync(run.ThreadId, Token)).Messages, m => m.Role == MessageRole.User);
        await Step(Result);
    }

    [Fact]
    public async Task FailedReceptionRequiresExplicitReconciliation()
    {
        using var a = new ScriptedChatClient(Assign(), Say("reconciled"));
        using var b = new ScriptedChatClient(Say("retained result"));
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            if (ctx.DeliveryId == null)
                next();
            return default;
        }]);
        await Setup(new("a", "", a, middleware: middleware), new("b", "", b));
        await Prompt();
        await Step(Start);
        var item = await Next(Result);
        Assert.Equal(RunFailure.Rejected, (await Step(Result)).Failure);
        Assert.True((await State()).Paused);
        Assert.Equal("retained result", (await State()).Receipts[^1].Delivery.Outcome!.Text);
        Assert.Empty(await Deliver(item));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt());
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Prompt("reconciled");
        Assert.DoesNotContain(a.Requests[^1].Messages, m => m.Text.Contains("retained result"));
        Assert.Single(b.Requests);
    }

    [Fact]
    public async Task ParentQueuePrecedesCompletionAndRejectsLosingPrompt()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(true), Say("working", gate), Say("steered"), Say("followed"), Say("summary"));
        using var b = new ScriptedChatClient(Say("done"));
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        var working = Step(ContinueParent);
        await gate.Entered.WaitAsync(Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "later", cancellationToken: Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.Steering, "now", cancellationToken: Token);
        await Step(Start);
        Assert.Empty((await State()).Eligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt("lost"));
        gate.Release();
        await working;
        Assert.Empty((await State()).Eligible);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prompt("lost"));
        await Step(Result);
        var snapshot = await _store.ReadAsync(_root, Token);
        Assert.Equal(["go", "now", "later"], snapshot.Messages.Where(m => m.Role == MessageRole.User)
            .Select(m => ((TextBlock)m.Content[0]).Text));
    }

    [Fact]
    public async Task PromptBeforeChildCompletionKeepsLeaseUntilSettlement()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(), Say("busy", gate), Say("summary"));
        using var b = new ScriptedChatClient(Say("done"));
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        var busy = Prompt("new input");
        await gate.Entered.WaitAsync(Token);
        await Step(Start);
        var result = Assert.Single((await State()).Pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Deliver(result));
        gate.Release();
        await busy;
        await Step(Result);
    }

    private sealed class Probe(ChatBarrier? gate = null) : ITool<string, string>
    {
        public int Count { get; private set; }
        public string Name => "probe";
        public string Description => "Local test";
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Count++;
            if (gate != null)
                await gate.WaitAsync(CancellationToken.None);
            return "private output";
        }
    }
    private static ChatScript Effect() => Call("probe", new() { ["input"] = "local" });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosureRetiresSiblingResultAndWaitsForGrandchild(bool consume)
    {
        var gate = new ChatBarrier();
        var probe = new Probe(gate);
        using var a = new ScriptedChatClient(Assign(), Say("noted"), Assign(true), Assign(true), Assign());
        using var b = new ScriptedChatClient(Assign(true, "c"), Assign(false, "c"), Say("early"));
        using var c = new ScriptedChatClient(Effect(), Say("saved"));
        await Setup(new("a", "", a), new("b", "", b), new("c", "", c, [probe]),
            new(MaxDepth: 2, MaxOpenTasks: 3));
        await Prompt();
        await Step(Start);
        await Step(ContinueParent);
        var starts = (await State()).Eligible.OrderBy(d => d.Position).ToArray();
        var blocked = Deliver(starts[0]);
        await gate.Entered.WaitAsync(Token);
        await Deliver(starts[1]);
        var result = await Next(Result);
        if (consume)
            await Step(Result);
        var key = (await State()).Tasks[0].Link.TaskId;
        Assert.True(await _runner.CancelLinkedAsync(_root, key, Token));
        Assert.False(await _runner.CancelLinkedAsync(_root, key, Token));
        Assert.NotNull((await _store.ReadAsync(starts[0].ToThreadId, Token)).Thread.ActiveRunId);
        Assert.Empty((await State()).Pending);
        Assert.Empty(await Deliver(result));
        Assert.Equal(consume ? 1 : 0, (await State()).Receipts.Count(r => r.Delivery == result));
        gate.Release();
        await blocked;
        var closed = await State();
        Assert.Equal(Interrupted, closed.Tasks[1].Status);
        Assert.Equal("saved", closed.Tasks[2].Outcome!.Text);
        Assert.Equal(Cancelled, Assert.Single(closed.Pending).Outcome!.Status);
        await ClearInterruptedAsync();
        Assert.Equal(1, probe.Count);
        await Step(Result);
        await Prompt();
        await Step(ContinueParent);
        await Step(ContinueParent);
        Assert.Equal(3, (await State()).Eligible.Length);
    }

    [Fact]
    public async Task AbortPausesQueueAndCancelsOnlyAttachedWork()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(true), Say("independent"), Assign(), Say("hold", gate), Say("drained"), Say("done"));
        using var b = new ScriptedChatClient();
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        await Step(ContinueParent);
        await Prompt();
        var active = Prompt("unrelated");
        await gate.Entered.WaitAsync(Token);
        await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, "queued", cancellationToken: Token);
        await _runner.AbortLinkedAsync(_root, Token);
        gate.Release();
        Assert.Equal(RunStatus.Cancelled, (await active).Run.Status);
        var state = await State();
        Assert.True(state.Paused);
        Assert.Equal(Ready, state.Tasks[0].Status);
        Assert.Equal(Cancelled, state.Tasks[1].Status);
        Assert.Single((await _store.ReadAsync(_root, Token)).PendingInputs);
        Assert.DoesNotContain(state.Eligible, d => d.Kind == Result);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Step(Result);
        Assert.True(await _runner.CancelLinkedAsync(_root, state.Tasks[0].Link.TaskId, Token));
        Assert.Equal(Cancelled, (await Next(Result)).Outcome!.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ProjectionFreezesOnlyApprovedExchanges(int count)
    {
        using var a = new ScriptedChatClient(Say("prior"), Effect(), Say("tool answer"),
            Assign(count: count), Say("later reply"));
        using var b = new ScriptedChatClient(Say("done"));
        await Setup(new("a", "private instructions", a, [new Probe()]), new("b", "specialist", b));
        await Prompt("permitted");
        await Prompt("private tool");
        await Prompt("private live");
        await Prompt("private later");
        await Step(Start);
        var request = Assert.Single(b.Requests);
        Assert.Equal(new AgentIdentity("b", "b").Compose("specialist"), request.Messages[0].Text);
        Assert.Equal(count, request.Messages.Count(m => m.Text == "permitted"));
        Assert.Equal(count, request.Messages.Count(m => m.Text == "prior"));
        Assert.DoesNotContain(request.Messages, m => m.Text.Contains("private"));
        Assert.Equal(count, (await State()).Tasks[0].SharedUserOrdinals.Length);
    }

    [Fact]
    public async Task RejectedAndMixedControlsNeverPublishOrInvoke()
    {
        var probe = new Probe();
        using var a = new ScriptedChatClient(Assign(target: "B"), Say("denied"), Assign(count: 3),
            Say("too many"), Assign(mixed: true), Say("mixed"), Assign(job: " "), Say("blank"),
            Assign(job: "rewrite"), Say("rejected"), Assign(job: "blocked"), Say("policy"));
        using var b = new ScriptedChatClient();
        var middleware = new AgentMiddleware(tool: [(ctx, next, _) =>
        {
            var json = ctx.Call.Arguments.GetRawText();
            next(json.Contains("rewrite") ? JsonElement.Parse(json.Replace("\"b\"", "\"c\"")) : null);
            return default;
        }]);
        await Setup(new("a", "", a, [probe], middleware: middleware,
            allowTool: (_, call) => !call.Arguments.GetRawText().Contains("blocked")), new("b", "", b));
        for (int i = 0; i < 6; i++)
            Assert.Equal(RunStatus.Completed, (await Prompt()).Run.Status);
        var invocations = (await _store.ReadAsync(_root, Token)).Invocations;
        Assert.Equal(7, invocations.Length);
        Assert.All(invocations, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
        Assert.Equal(0, probe.Count);
        Assert.Empty((await State()).Tasks);
        Assert.Empty(b.Requests);
    }

    [Fact]
    public async Task ModeAndStoreBoundaries()
    {
        using var a = new ScriptedChatClient(Assign());
        using var b = new ScriptedChatClient();
        var child = new AgentDefinition("b", "", b);
        await Setup(new("a", "", a), child);
        await Prompt();
        var id = (await Next(Start)).ToThreadId;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RunAsync(child, id, "human", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.EnqueueAsync(child, id,
            QueuedInputKind.Steering, "human", cancellationToken: Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(_runner.DrainAsync(child, id, Token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentRunner(_store).RunAsync(_parent, _root, "prompt", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PiDispatcher(_store, child, new("api", "provider", "model")).AttachAsync(id, Token));
        var registry = new AgentRegistry([new(_parent, ["b"]), new(child)]);
        var second = AgentRunner.CreateLinked(_store, registry, [new("a", "b")]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.ReadLinkedAsync(_root, Token).AsTask());
        Assert.Throws<ArgumentException>(() => AgentRunner.CreateLinked(_store, registry, [new("b", "a")]));
        Assert.Throws<ArgumentException>(() => AgentRunner.CreateLinked(_store, registry, [new("a", "b"), new("a", "b")]));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var sqlite = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
            var persistent = AgentRunner.CreateLinked(sqlite, registry, [new("a", "b")]);
            var unmarked = await sqlite.CreateThreadAsync("a", Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => persistent.AttachTaskRootAsync(unmarked.Id, Token).AsTask());
            await Assert.ThrowsAsync<NotSupportedException>(() => second.AttachTaskRootAsync(_root, Token).AsTask());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task SelfGrantAtDepthAndQuestionLimit()
    {
        Dictionary<string, object?> answer = [];
        using var a = new ScriptedChatClient(Assign(target: "a"), Ask(), Reply(answer), Ask("again"), Say("done"));
        _parent = new("a", "", a);
        _runner = AgentRunner.CreateLinked(_store, new([new(_parent, ["a"])]),
            [new("a", "a")], new(MaxQuestionsPerTask: 1));
        _root = (await _runner.CreateThreadAsync("a", Token)).Id;
        await Prompt();
        Assert.NotEqual(_root, (await Step(Start)).ThreadId);
        Assert.DoesNotContain(a.Requests[1].Options!.Tools!, t => t.Name == "delegate_task");
        Address(answer, await Next(Question));
        await Step(Question);
        await Step(Answer);
        Assert.Equal("done", (await Next(Result)).Outcome!.Text);
        Assert.Null(a.Requests[3].Options?.Tools);
    }

    [Fact]
    public async Task EpisodeCapSurvivesResultReceipt()
    {
        using var a = new ScriptedChatClient(Assign(), Assign(), Say("cap"), Assign());
        using var b = new ScriptedChatClient(Say("done"));
        await Setup(new("a", "", a), new("b", "", b), limits: new(MaxTasksPerEpisode: 1));
        await Prompt();
        await Step(Start);
        await Step(Result);
        Assert.Single((await State()).Tasks);
        Assert.Null(a.Requests[1].Options?.Tools);
        await Prompt();
        Assert.Equal(2, (await State()).Tasks.Length);
    }

    [Fact]
    public async Task DisposeAfterAdmissionCannotReplay()
    {
        using var a = new ScriptedChatClient(Assign());
        using var b = new ScriptedChatClient();
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        var start = await Next(Start);
        await using (var reader = _runner.DeliverAsync(_root, start.DeliveryId, Token).GetAsyncEnumerator(Token))
            Assert.True(await reader.MoveNextAsync());
        Assert.Empty(await Deliver(start));
        Assert.Equal(Cancelled, (await Next(Result)).Outcome!.Status);
        Assert.Empty(b.Requests);
        Assert.Null((await _store.ReadAsync(start.ToThreadId, Token)).Thread.ActiveRunId);
    }

    [Theory]
    [InlineData("oversize", RunFailure.Limit)]
    [InlineData("failure", RunFailure.Model)]
    [InlineData("deadline", RunFailure.Timeout)]
    public async Task ChildFailureHasOneBoundedOutcome(string scenario, RunFailure expected)
    {
        using var a = new ScriptedChatClient(Assign(), Say("reconciled"));
        using var b = new ScriptedChatClient(scenario switch
        {
            "failure" => new ChatScript([], Fault: new InvalidOperationException("private error")),
            "deadline" => Say("unfinished", new ChatBarrier()),
            _ => Say(new string('x', 70000))
        });
        await Setup(new("a", "", a, limits: new(maxInputChars: 600)),
            new("b", "", b, limits: new(timeout: TimeSpan.FromSeconds(1))));
        await Prompt();
        await Step(Start);
        var result = await Next(Result);
        Assert.Equal(new TaskOutcome(Failed, null, expected), result.Outcome);
        await Step(Result);
        Assert.Empty(await Deliver(result));
        Assert.DoesNotContain(a.Requests[^1].Messages, m => m.Text.Contains("private error"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrAfterCallbackFailureDiscardsControl(bool cancel)
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign());
        using var b = new ScriptedChatClient();
        var middleware = new AgentMiddleware(run: [(_, next, _) =>
        {
            next(async (_, _) =>
            {
                await gate.WaitAsync(Token);
                if (!cancel)
                    throw new InvalidOperationException();
            });
            return default;
        }]);
        await Setup(new("a", "", a, middleware: middleware), new("b", "", b));
        var work = Prompt();
        await gate.Entered.WaitAsync(Token);
        Assert.Empty((await State()).Tasks);
        if (cancel)
            Assert.True(await _runner.AbortLinkedAsync(_root, Token));
        gate.Release();
        Assert.Equal(cancel ? RunStatus.Cancelled : RunStatus.Failed, (await work).Run.Status);
        Assert.Empty((await State()).Pending);
        Assert.Empty((await State()).Tasks);
        Assert.Empty(b.Requests);
    }

    [Fact]
    public async Task ConcurrentPublicationChargesLastSlotOnce()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(true), Assign());
        using var b = new ScriptedChatClient(Assign(target: "c"));
        using var c = new ScriptedChatClient();
        var middleware = new AgentMiddleware(run: [(_, next, _) =>
        {
            next(async (_, _) => await gate.WaitAsync(Token));
            return default;
        }]);
        await Setup(new("a", "", a), new("b", "", b, middleware: middleware),
            new("c", "", c), new(MaxDepth: 2, MaxOpenTasks: 2));
        await Prompt();
        var child = Step(Start);
        await gate.Entered.WaitAsync(Token);
        await Step(ContinueParent);
        gate.Release();
        Assert.Equal(RunFailure.Limit, (await child).Failure);
        Assert.Equal(2, (await State()).Tasks.Length);
        Assert.Empty(c.Requests);
    }

    [Fact]
    public async Task ClosingQuestionWhileAnswerSettlesDoesNotReopenChild()
    {
        Dictionary<string, object?> reply = [];
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(), Reply(reply));
        using var b = new ScriptedChatClient(Ask());
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            next(ctx.DeliveryId == null ? null : async (_, _) => await gate.WaitAsync(Token));
            return default;
        }]);
        await Setup(new("a", "", a, middleware: middleware), new("b", "", b));
        await Prompt();
        await Step(Start);
        var question = await Next(Question);
        Address(reply, question);
        var answering = Step(Question);
        await gate.Entered.WaitAsync(Token);
        Assert.True(await _runner.CancelLinkedAsync(_root, question.TaskId, Token));
        gate.Release();
        Assert.Equal(RunFailure.Rejected, (await answering).Failure);
        var state = await State();
        Assert.Equal(Cancelled, Assert.Single(state.Pending).Outcome!.Status);
        Assert.Empty(state.Eligible);
        Assert.Single(b.Requests);
    }

    [Fact]
    public async Task AbortLogicalWaitLeavesExternalWorkAndOtherRootsAlone()
    {
        using var a = new ScriptedChatClient(Assign(), Assign());
        using var b = new ScriptedChatClient(Say("other"));
        using var detached = new CancellationTokenSource();
        int cancellations = 0;
        using var registration = detached.Token.Register(() => cancellations++);
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        var start = await Next(Start);
        var other = (await _runner.CreateThreadAsync("a", Token)).Id;
        await _runner.RunAsync(_parent, other, "other", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(_runner.DeliverAsync(other, start.DeliveryId, Token)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Read(_runner.DeliverAsync(other, Guid.NewGuid(), Token)));
        ILinkedReader reader = _runner;
        var frozen = await reader.ReadLinkedAsync(other, Token);
        Assert.DoesNotContain(frozen.Tasks, t => t.Link.TaskId == start.TaskId);
        Assert.True(await _runner.AbortLinkedAsync(_root, Token));
        Assert.Empty(await Deliver(start));
        Assert.Empty((await State()).Eligible);
        await _runner.ClearQueueAsync(_root, Token);
        Assert.True((await State()).Paused);
        await Read(_runner.DrainAsync(_parent, _root, Token));
        Assert.Equal(Cancelled, (await Next(Result)).Outcome!.Status);
        await Read(_runner.DeliverAsync(other, Assert.Single(frozen.Eligible).DeliveryId, Token));
        Assert.Equal(Ready, Assert.Single(frozen.Tasks).Status);
        Assert.Equal(Completed, Assert.Single((await reader.ReadLinkedAsync(other, Token)).Tasks).Status);
        Assert.Equal(0, cancellations);
    }

    [Fact]
    public async Task ExactUtf8ContextBoundaryRejectsBeforeChildCreation()
    {
        using var a = new ScriptedChatClient(Assign(), Assign(), Assign(), Say("rejected"));
        using var b = new ScriptedChatClient(Say("first"), Say("second"));
        await Setup(new("a", "", a), new("b", "😀", b));
        await Prompt();
        await Step(Start);
        var request = Assert.Single(b.Requests);
        var tool = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(request.Options!.Tools!));
        var utf8 = System.Text.Encoding.UTF8;
        var size = request.Messages.Sum(m => utf8.GetByteCount(m.Text)) + utf8.GetByteCount(tool.Description)
            + utf8.GetByteCount(tool.Name) + utf8.GetByteCount(tool.JsonSchema.GetRawText());
        foreach (int limit in new[] { size, size - 1 })
        {
            await Setup(new("a", "", a), new("b", "😀", b, limits: new(maxContextBytes: limit)));
            await Prompt();
            if (limit == size)
                Assert.Equal(RunStatus.Completed, (await Step(Start)).Status);
            else
                Assert.Empty((await State()).Tasks);
        }
        Assert.Equal(2, b.Requests.Length);
    }

    [Fact]
    public async Task DisposingBusyParentCancelsChildBeforeParentSettlement()
    {
        using var a = new ScriptedChatClient(Assign(true), Say("working", new ChatBarrier()));
        using var b = new ScriptedChatClient(Say("working", new ChatBarrier()));
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        var start = await Next(Start);
        var parent = await Next(ContinueParent);
        var child = Deliver(start);
        await using (var reader = _runner.DeliverAsync(_root, parent.DeliveryId, Token).GetAsyncEnumerator(Token))
        {
            while (await reader.MoveNextAsync())
                if (reader.Current is TextDelta)
                    break;
        }
        var events = await child.WaitAsync(Token);
        Assert.Equal(RunStatus.Cancelled, Assert.IsType<RunEnded>(events[^1]).Result.Run.Status);
        Assert.True((await State()).Paused);
        Assert.Equal(Cancelled, Assert.Single((await State()).Tasks).Status);
    }

    [Fact]
    public async Task TargetedCancellationLeavesSiblingAndParentRunning()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(true), Assign(true), Say("unrelated", gate),
            Say("noted"), Say("summary"));
        using var b = new ScriptedChatClient(Say("sibling done"));
        await Setup(new("a", "", a), new("b", "", b));
        await Prompt();
        await Step(ContinueParent);
        var tasks = (await State()).Tasks;
        var active = Step(ContinueParent);
        await gate.Entered.WaitAsync(Token);
        Assert.True(await _runner.CancelLinkedAsync(_root, tasks[0].Link.TaskId, Token));
        Assert.False(await _runner.CancelLinkedAsync(_root, tasks[0].Link.TaskId, Token));
        await Step(Start);
        Assert.False(await _runner.CancelLinkedAsync(_root, tasks[1].Link.TaskId, Token));
        gate.Release();
        Assert.Equal(RunStatus.Completed, (await active).Status);
        Assert.Equal(Cancelled, (await Next(Result)).Outcome!.Status);
        await Step(Result);
        Assert.Equal("sibling done", (await Next(Result)).Outcome!.Text);
        await Step(Result);
        Assert.Empty((await State()).Pending);
    }

    [Fact]
    public async Task GroupedQueueInputNeverBecomesSharedContext()
    {
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Say("prior", gate), Say("group answer"), Assign(count: 2));
        using var b = new ScriptedChatClient(Say("done"));
        await Setup(new("a", "", a), new("b", "", b));
        _runner.Modes = new(FollowUp: QueueMode.All);
        var prior = Prompt("permitted");
        await gate.Entered.WaitAsync(Token);
        foreach (var text in new[] { "private one", "private two" })
            await _runner.EnqueueAsync(_parent, _root, QueuedInputKind.FollowUp, text, cancellationToken: Token);
        gate.Release();
        await prior;
        await Prompt();
        await Step(Start);
        Assert.Single((await State()).Tasks[0].SharedUserOrdinals);
        Assert.DoesNotContain(b.Requests[0].Messages, m => m.Text.Contains("private"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuestionVisibilityFollowsInitialAuthorizationOnly(bool timeout)
    {
        const string payload = "unique clarification";
        var reply = new Dictionary<string, object?>();
        using var a = new ScriptedChatClient(Assign(), Say("normal response"), Reply(reply));
        using var b = new ScriptedChatClient(Ask(payload), Say("resolved"));
        var middleware = new AgentMiddleware(run: [async (ctx, next, stop) =>
        {
            if (timeout && ctx.DeliveryId != null)
                await Task.Delay(Timeout.Infinite, stop);
            next();
        }], model: [(ctx, next, _) =>
        {
            if (ctx.Run.DeliveryId == null)
                next();
            return default;
        }]);
        await Setup(new("a", "", a, limits: new(timeout: TimeSpan.FromSeconds(1)), middleware: middleware),
            new("b", "", b));
        await Prompt();
        await Step(Start);
        var q = await Next(Question);
        var received = await Step(Question);
        Assert.Equal(timeout ? RunFailure.Timeout : RunFailure.Rejected, received.Failure);
        Assert.Equal(0, received.ModelCalls);
        Assert.Empty(await Deliver(q));
        await Read(_runner.DrainAsync(_parent, _root, Token));
        await Prompt("unrelated");
        var context = string.Join("\n", a.Requests[^1].Messages.Select(m => m.Text));
        foreach (var value in new[] { payload, q.QuestionId!.Value.ToString(), q.TaskId.ToString() })
            Assert.Equal(!timeout, context.Contains(value, StringComparison.Ordinal));
        Assert.Equal(WaitingForParent, (await State()).Tasks[0].Status);

        // Supplying IDs cannot override missing authorization.
        Address(reply, q);
        await Prompt($"Resolve {q.TaskId} / {q.QuestionId} with file B");
        if (timeout)
        {
            Assert.DoesNotContain(a.Requests[^1].Options!.Tools ?? [], t => t.Name == "answer_child");
            Assert.Empty((await State()).Pending);
            Assert.Equal(WaitingForParent, (await State()).Tasks[0].Status);
            Assert.Single(b.Requests);
            return;
        }
        await Step(Answer);
        Assert.Equal("resolved", (await Next(Result)).Outcome!.Text);
    }

    private static int MandatoryBytes(ChatRequest request)
    {
        var utf8 = System.Text.Encoding.UTF8;
        var tools = request.Options!.Tools!.Cast<AIFunctionDeclaration>();
        return utf8.GetByteCount(request.Messages[0].Text + request.Messages[^1].Text) + tools.Sum(t =>
            utf8.GetByteCount(t.Description) + utf8.GetByteCount(t.Name) + utf8.GetByteCount(t.JsonSchema.GetRawText()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestionPreflightIncludesSiblingOrIntermediateBrief(bool nested)
    {
        int boundary = 0;
        foreach (int pass in new[] { 0, 1, 2 })
        {
            var budget = new RunLimits(maxContextBytes: pass == 0 ? 100000 : boundary - (pass - 1));
            using var recipient = nested
                ? new ScriptedChatClient(Assign(target: "c"), Ask("relay"))
                : new ScriptedChatClient(Assign(), Assign(), Say("first relay"), Say("second relay"));
            using var sender = nested
                ? new ScriptedChatClient(Ask("second question"), Say("too big"))
                : new ScriptedChatClient(Ask("first question"), Ask("second question"), Say("too big"));
            using var root = new ScriptedChatClient(Assign(job: "intermediate assignment"));
            if (nested)
            {
                await Setup(new("a", "", root), new("b", "", recipient, limits: budget), new("c", "", sender),
                    new(MaxDepth: 2));
                await Prompt();
                await Step(Start);
            }
            else
            {
                await Setup(new("a", "", recipient, limits: budget), new("b", "", sender));
                await Prompt();
                await Prompt();
                await Deliver((await State()).Eligible.MinBy(d => d.Position)!);
                await Step(Question);
            }
            var run = await Step(Start);
            var state = await State();
            if (pass == 2)
            {
                Assert.DoesNotContain(state.Pending, d => d.Kind == Question);
                var snapshot = await _store.ReadAsync(run.ThreadId, Token);
                Assert.Equal(InvocationStatus.Rejected, Assert.Single(snapshot.Invocations).Status);
                Assert.Null(state.Tasks[^1].OpenQuestion);
                continue;
            }
            Assert.Equal(RunStatus.Completed, (await Step(Question)).Status);
            var request = recipient.Requests[^1];
            Assert.Contains(nested ? "intermediate assignment" : "first question", request.Messages[^1].Text);
            Assert.Contains("second question", request.Messages[^1].Text);
            if (pass == 0)
                boundary = MandatoryBytes(request);
            else
                Assert.Equal(boundary, MandatoryBytes(request));
        }
    }

    [Fact]
    public async Task AnswerPreflightIncludesIntermediateParentsOpenQuestion()
    {
        int boundary = 0;
        foreach (int pass in new[] { 0, 1, 2 })
        {
            var upstream = new Dictionary<string, object?>();
            var downstream = new Dictionary<string, object?>();
            using var a = new ScriptedChatClient(Assign(), Reply(upstream), Say("shorten answer"));
            using var b = new ScriptedChatClient(Assign(target: "c"), Ask("clarify"), Reply(downstream));
            using var c = new ScriptedChatClient(Ask("nested question"));
            var budget = new RunLimits(maxContextBytes: pass == 0 ? 100000 : boundary - (pass - 1));
            await Setup(new("a", "", a), new("b", "", b, limits: budget), new("c", "", c), new(MaxDepth: 2));
            await Prompt();
            await Step(Start);
            await Step(Start);
            Address(downstream, await Next(Question));
            await Step(Question);
            var q = await Next(Question);
            Address(upstream, q, new string('x', 2048));
            await Step(Question);
            if (pass == 2)
            {
                var state = await State();
                Assert.Empty(state.Pending);
                Assert.Equal(q.QuestionId, state.Tasks[0].OpenQuestion!.QuestionId);
                Assert.Equal(InvocationStatus.Rejected, (await _store.ReadAsync(_root, Token)).Invocations[^1].Status);
                continue;
            }
            Assert.Equal(RunStatus.Completed, (await Step(Answer)).Status);
            var request = b.Requests[^1];
            Assert.Contains("nested question", request.Messages[^1].Text);
            if (pass == 0)
                boundary = MandatoryBytes(request);
            else
                Assert.Equal(boundary, MandatoryBytes(request));
        }
    }

    [Fact]
    public async Task InterruptedEffectSurvivesReducedParentBudget()
    {
        // A separate run measures the declaration cost with no open questions.
        using var sizing = new ScriptedChatClient(Say("measure"));
        var gate = new ChatBarrier();
        var probe = new Probe(gate);
        using var b = new ScriptedChatClient(Effect(), Ask("sibling question"));
        var child = new AgentDefinition("b", "", b, [probe]);
        await Setup(new("a", "", sizing), child);
        await Prompt("x");
        int declarations = MandatoryBytes(sizing.Requests[0]) - 1;
        const int size = 6000;
        using var a = new ScriptedChatClient(Assign(job: new string('x', size)), Assign(), Say("relay"));
        await Setup(new("a", "", a, limits: new(maxContextBytes: declarations + size + 500)), child);
        await Prompt();
        await Prompt();
        var starts = (await State()).Eligible.OrderBy(d => d.Position).ToArray();
        var running = Deliver(starts[0]);
        await gate.Entered.WaitAsync(Token);
        try
        {
            await Deliver(starts[1]);
            await Step(Question);
            Assert.True(await _runner.CancelLinkedAsync(_root, starts[0].TaskId, Token));
        }
        finally { gate.Release(); }
        await running;
        await ClearInterruptedAsync();
        var result = await Next(Result);
        Assert.Equal(new TaskOutcome(Interrupted, null, null), result.Outcome);
        Assert.Equal(Interrupted, (await State()).Tasks[0].Status);
        Assert.Equal(InvocationStatus.Uncertain, Assert.Single((await _store.ReadAsync(starts[0].ToThreadId, Token)).Invocations).Status);
        Assert.Equal(RunFailure.ContextLimit, (await Step(Result)).Failure);
        Assert.Equal(Interrupted, (await State()).Receipts[^1].Delivery.Outcome!.Status);
        Assert.Empty(await Deliver(result));
        Assert.Empty(await Deliver(starts[0]));
        Assert.Equal(1, probe.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuestionBudgetRecheckedAcrossPublicationAndAdmission(bool holdPublication)
    {
        // Either question fits alone. Together their required text exceeds the budget.
        var gate = new ChatBarrier();
        using var a = new ScriptedChatClient(Assign(), Assign(job: "second"), Say("relay first"));
        using var b = new ScriptedChatClient(Ask(new string('a', 4000)), Ask(new string('b', 4000)));
        var middleware = new AgentMiddleware(run: [(ctx, next, _) =>
        {
            next(holdPublication && ctx.Input.Contains("second") ? async (_, _) => await gate.WaitAsync(Token) : null);
            return default;
        }]);
        await Setup(new("a", "", a, limits: new(maxContextBytes: 8000)), new("b", "", b, middleware: middleware));
        await Prompt();
        await Prompt();
        var starts = (await State()).Eligible.OrderBy(d => d.Position).ToArray();
        await Deliver(starts[0]);
        var second = Deliver(starts[1]);
        if (holdPublication)
            await gate.Entered.WaitAsync(Token);
        else
            await second;
        try { Assert.Equal(RunStatus.Completed, (await Step(Question)).Status); }
        finally { gate.Release(); }
        var source = Assert.IsType<RunEnded>((await second)[^1]).Result.Run;
        if (holdPublication)
        {
            Assert.Equal(RunFailure.Limit, source.Failure);
            Assert.DoesNotContain((await State()).Pending, d => d.Kind == Question);
        }
        else
        {
            Assert.Equal(RunStatus.Completed, source.Status);
            Assert.Equal(RunFailure.ContextLimit, (await Step(Question)).Failure);
        }
        Assert.Equal(3, a.Requests.Length);
    }
}
