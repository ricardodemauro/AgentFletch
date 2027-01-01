using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class DeferredToolTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    [Fact]
    public void DelegationExamplesBindToTheActualControlContracts()
    {
        var tools = ToolDescriptor.Register([
            new ControlTool<TransferArguments>("transfer_to_agent", "Transfer"),
            new ControlTool<ReturnArguments>("return_to_agent", "Return"),
            new ControlTool<DelegateInput>("delegate_task", "Link"),
            new ControlTool<DetachInput>("detach_task", "Detach"),
            new ControlTool<AskInput>("ask_parent", "Ask"),
            new ControlTool<AnswerInput>("answer_child", "Answer")
        ]);
        var recipe = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "delegation-v1.md")).ReplaceLineEndings("\n");
        var examples = recipe.Split('`').Where(t => t.StartsWith('{') || t.StartsWith("json\n", StringComparison.Ordinal));
        var names = new HashSet<string>();
        foreach (var example in examples)
        {
            var text = example.StartsWith('{') ? example : example[4..];
            var envelope = JsonElement.Parse(text.Replace("<task UUID>", Guid.NewGuid().ToString())
                .Replace("<question UUID>", Guid.NewGuid().ToString()), new JsonDocumentOptions { AllowDuplicateProperties = false });
            Assert.Equal(2, envelope.EnumerateObject().Count());
            var name = envelope.GetProperty("name").GetString()!;
            Assert.True(names.Add(name));
            var args = envelope.GetProperty("arguments");
            if (name == "list_agents") Assert.Empty(args.EnumerateObject());
            else Assert.NotNull(tools[name].Prepare(args.GetRawText()));
        }
        Assert.True(names.SetEquals(tools.Keys.Append("list_agents")));
    }

    private sealed record Query([Range(1, 3)] int Limit);
    private sealed record Request(Query[] Queries);
    private sealed record Result(bool Retrieved, string Reason);

    private sealed class Probe(string name) : ITool<Request, Result>
    {
        public string Name => name;
        public string Description => "Synthetic retrieval.";
        public List<ToolContext> Calls { get; } = [];
        public ValueTask<Result> ExecuteAsync(Request input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls.Add(context);
            if (context.CallId == "lost")
                throw new IOException("secret-marker");
            return ValueTask.FromResult(new Result(false, "route_denied"));
        }
    }

    private static ChatScript Batch(params FunctionCallContent[] calls) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [.. calls]) { FinishReason = ChatFinishReason.ToolCalls }]);

    private static FunctionCallContent Load() =>
        new("load", "load_skill", new Dictionary<string, object?> { ["skill_id"] = "review-v1" });

    private bool _allowed = true;
    private AgentRegistry Registry(Probe probe, ScriptedChatClient model, AgentMiddleware? middleware = null)
    {
        var path = _root.CreateSubdirectory("skills");
        File.WriteAllText(Path.Combine(path.CreateSubdirectory("review-v1").FullName, "SKILL.md"), "Check one document.");
        var registration = new AgentRegistration(new("lead", "", model, [probe], middleware: middleware),
            allowedSkills: ["review-v1"], skillRoot: path.FullName)
        {
            OnDemand = new([new("review-v1", "Review") { DeferredTools = probe.Name == "read_file" ? [] : [probe.Name] }])
            {
                MayDisclose = (_, _) => _allowed
            }
        };
        return new AgentRegistry([registration]);
    }

    private static FunctionCallContent Call(string id, object limit, bool proxy = true, string name = "fetch_page")
    {
        var args = new Dictionary<string, object?> { ["queries"] = new[] { new { limit } } };
        return proxy ? new(id, "call_tool", new Dictionary<string, object?> { ["name"] = name, ["arguments"] = args })
            : new(id, name, args);
    }

    [Fact]
    public async Task ExplicitLinkedClearanceAllowsNewWorkButNeverRestoresTheEarlierLoad()
    {
        var probe = new Probe("fetch_page");
        using var model = new ScriptedChatClient(Batch(Load()), Batch(Call("lost", 1)), Batch(Call("fresh", 1)),
            new ChatScript([new(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop }]));
        var state = Path.Join(_root.FullName, "db");
        var registry = Registry(probe, model);
        var agent = registry.Get("lead").Definition;
        async Task<AgentRunner> Open() => AgentRunner.CreateLinked(await SqliteAgentStore.OpenAsync(state, Token), registry, []);
        var runner = await Open();
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        Assert.Equal(RunStatus.Interrupted, (await runner.RunAsync(agent, thread.Id, "check", Token)).Run.Status);
        var hold = Assert.Single(await runner.InspectTaskEffectHoldsAsync(thread.Id, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, thread.Id, "blocked", Token));
        Assert.True(await runner.ClearTaskEffectHoldAsync(hold, Guid.NewGuid(), Token));
        runner = await Open();
        await runner.AttachTaskRootAsync(thread.Id, Token);
        await runner.DrainAsync(agent, thread.Id, Token).ToListAsync(Token);
        var fresh = await runner.RunAsync(agent, thread.Id, "new work", Token);
        Assert.Equal(RunStatus.Completed, fresh.Run.Status);
        Assert.Contains("skill_not_loaded", Assert.Single(fresh.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>()).Text);
        Assert.Equal("lost", Assert.Single(probe.Calls).CallId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CorrectThenRefuseThenLoseSettlementAndReopen(bool proxy, bool hybrid)
    {
        var probe = new Probe(proxy ? "fetch_page" : "read_file");
        FunctionCallContent Invoke(string id, object limit) => Call(id, limit, proxy, probe.Name);
        using var model = new ScriptedChatClient([.. hybrid ? new[] { Batch(Load()) } : [], Batch(Invoke("wrong", 4)),
            Batch(Invoke("refusal", proxy ? "2" : 2)), Batch(Invoke("lost", 1), Invoke("later", 1))]);
        List<RunMeasurement> measured = [];
        var policy = new AgentMiddleware { ToolErrors = new(), Telemetry = new(measured.Add) };
        var agent = hybrid ? Registry(probe, model, policy).Get("lead").Definition :
            new AgentDefinition("lead", "", model, [probe], middleware: policy);
        var state = Path.Join(_root.FullName, "db");
        Guid thread;
        Guid run;
        {
            var db = await SqliteAgentStore.OpenAsync(state, Token);
            var runner = new AgentRunner(db);
            thread = (await runner.CreateThreadAsync(agent.Id, Token)).Id;
            var outcome = await runner.RunAsync(agent, thread, "check", Token);
            run = outcome.Run.Id;
            Assert.Equal(RunStatus.Interrupted, outcome.Run.Status);
        }
        var calls = model.Requests[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>();
        var reopened = await SqliteAgentStore.OpenAsync(state, Token);
        var snapshot = await reopened.ReadAsync(thread, Token);
        var terminal = Assert.Single(measured);
        Assert.Equal(run, terminal.RunId);
        Assert.Equal(RunStatus.Interrupted, terminal.Status);
        Assert.DoesNotContain("secret-marker", JsonSerializer.Serialize(terminal));
        foreach (var invocation in snapshot.Invocations)
        {
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(invocation.Call.CallId)));
            var metric = Assert.Single(terminal.Receipts, m => m.CallHash == digest);
            Assert.Equal(invocation.Status, metric.Status);
            Assert.Equal(invocation.Call.CallId is not ("wrong" or "later"), metric.Dispatched);
            if (invocation.Call.CallId == "wrong") Assert.Equal("invalid_arguments", metric.Reason);
            if (invocation.Call.CallId == "later") Assert.Equal("skipped", metric.Reason);
            if (invocation.Call.CallId == "lost") Assert.Equal("uncertain_effect", metric.Reason);
            if (invocation.Call.CallId == "refusal") Assert.Null(metric.Reason);
        }
        Assert.Equal(["refusal", "lost"], probe.Calls.Select(c => c.CallId));
        Assert.All(probe.Calls, c => Assert.Equal(run, c.RunId));
        var receipts = snapshot.Invocations.ToDictionary(i => i.Call.CallId);
        var results = model.Requests[^1].Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().ToDictionary(r => r.CallId);
        foreach (var id in new[] { "wrong", "refusal" })
        {
            Assert.Equal(proxy ? "call_tool" : probe.Name, calls.Single(c => c.CallId == id).Name);
            Assert.Equal(receipts[id].Result!.Text, results[id].Result);
        }
        Assert.Equal(InvocationStatus.Rejected, receipts["wrong"].Status);
        var correction = JsonElement.Parse(receipts["wrong"].Result!.Text);
        Assert.Equal("invalid_arguments", correction.GetProperty("code").GetString());
        Assert.False(correction.GetProperty("executed").GetBoolean());
        Assert.Contains("queries", correction.GetProperty("expected").GetRawText());
        var refusal = receipts["refusal"];
        Assert.Equal(InvocationStatus.Succeeded, refusal.Status);
        Assert.False(refusal.Result!.IsError);
        Assert.Equal(probe.Name, refusal.Call.Name);
        Assert.Equal(2, refusal.Call.Arguments.GetProperty("queries")[0].GetProperty("limit").GetInt32());
        Assert.Equal("""{"retrieved":false,"reason":"route_denied"}""", refusal.Result!.Text);
        Assert.Equal(InvocationStatus.Uncertain, receipts["lost"].Status);
        Assert.Equal(probe.Name, receipts["lost"].Call.Name);
        Assert.DoesNotContain("secret-marker", receipts["lost"].Result!.Text);
        Assert.Equal(InvocationStatus.Rejected, receipts["later"].Status);
        Assert.Equal(RunFailure.Rejected, (await new AgentRunner(reopened).RunAsync(agent, thread, "again", Token)).Run.Failure);
        Assert.Equal(hybrid ? 4 : 3, model.Requests.Length);
    }

    [Fact]
    public async Task HiddenAndUnregisteredNamesReturnTheSameError()
    {
        _allowed = false;
        var probe = new Probe("fetch_page");
        using var model = new ScriptedChatClient(Batch(Load()),
            Batch(Call("hidden", 1), Call("unknown", 1, name: "guess")),
            new ChatScript([new(ChatRole.Assistant, "stop") { FinishReason = ChatFinishReason.Stop }]));
        var agent = Registry(probe, model).Get("lead").Definition;
        var runner = new AgentRunner(new InMemoryAgentStore());
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "review", Token);
        var receipts = result.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>().ToArray();
        Assert.DoesNotContain("fetch_page", receipts[0].Text);
        Assert.Contains("unknown_tool", receipts[1].Text);
        Assert.Equal(receipts[1].Text, receipts[2].Text);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task ALoadMustSettleBeforeUseAndRevocationStopsDispatchAfterMiddleware()
    {
        var probe = new Probe("fetch_page");
        using var model = new ScriptedChatClient(Batch(Load(), Call("same", 1)), Batch(
            Call("locale", "1,0"), Call("truncate", "1.2"), Call("overflow", "4294967297"),
            Call("recursive", 1, name: "call_tool"), Call("hidden", 1, false)), Batch(Call("invalidated", 5), Call("revoked", 1)),
            new ChatScript([new(ChatRole.Assistant, "stop") { FinishReason = ChatFinishReason.Stop }]));
        var agent = Registry(probe, model, new(tool: [(ctx, next, _) =>
        {
            if (ctx.Call.CallId == "revoked")
            {
                Assert.Equal("fetch_page", ctx.Call.Name);
                _allowed = false;
            }
            next();
            return default;
        }])).Get("lead").Definition;
        var store = new InMemoryAgentStore();
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var result = await runner.RunAsync(agent, thread.Id, "review", Token);
        Assert.Equal(RunFailure.Rejected, result.Run.Failure);
        Assert.Equal(3, model.Requests.Length);
        var receipts = result.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>().ToArray();
        Assert.Contains("queries", receipts[0].Text);
        Assert.Equal(["skill_not_loaded", "invalid_arguments", "invalid_arguments", "invalid_arguments",
            "unknown_tool", "permission_denied", "permission_denied", "permission_denied"],
            receipts.Skip(1).Select(r => JsonElement.Parse(r.Text).GetProperty("code").GetString()));
        Assert.DoesNotContain("queries", receipts[^2].Text);
        Assert.False(_allowed);
        Assert.Empty(probe.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopRepeatedUnchangedCallsUnlessExplicitlyPolling(bool proxy, bool polling)
    {
        var probe = new Probe(proxy ? "fetch_page" : "read_file");
        ChatScript Invoke(string id, object limit) => Batch(Call(id, limit, proxy, probe.Name));
        using var model = new ScriptedChatClient(Batch(Load()), Invoke("invalid", 4), Invoke("a", 1),
            Invoke("b", proxy ? "1" : 1), Invoke("c", 1),
            new ChatScript([new(ChatRole.Assistant, "Unavailable") { FinishReason = ChatFinishReason.Stop }]));
        var agent = Registry(probe, model, new() { LoopDetection = new(2, polling ? [probe.Name] : []) }).Get("lead").Definition;
        var store = await SqliteAgentStore.OpenAsync(Path.Join(_root.FullName, "db"), Token);
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        var outcome = await runner.RunAsync(agent, thread.Id, "check", Token);
        Assert.Equal(polling ? RunStatus.Completed : RunStatus.Failed, outcome.Run.Status);
        Assert.Equal(polling ? 3 : 2, probe.Calls.Count);
        var receipt = (await store.ReadAsync(thread.Id, Token)).Invocations.Single(i => i.Call.CallId == "c");
        Assert.Equal(polling ? InvocationStatus.Succeeded : InvocationStatus.Rejected, receipt.Status);
        if (!polling)
        {
            Assert.Equal(RunFailure.Limit, outcome.Run.Failure);
            Assert.Contains("no_progress", receipt.Result!.Text);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerConfirmationBindsEffectiveArgumentsRunAndBothSidesOfExecutingCheckpoint(bool proxy)
    {
        var probe = new Probe(proxy ? "fetch_page" : "read_file");
        ChatScript Invoke() => Batch(Call("repeat", proxy ? "2" : 2, proxy, probe.Name));
        ChatScript Done() => new([new(ChatRole.Assistant, "done") { FinishReason = ChatFinishReason.Stop }]);
        using var model = new ScriptedChatClient(Batch(Load()), Invoke(), Done(), Batch(Load()), Invoke(), Done(),
            Batch(Load()), Invoke(), Done(), Batch(Load()), Invoke());
        ToolApproval? approved = null;
        int checks = 0;
        int attempt = 0;
        ValueTask Confirm(ToolCallContext context, ToolNext next, CancellationToken token)
        {
            if (context.Call.Name == probe.Name)
            {
                attempt++;
                if (attempt != 2) approved = ToolApproval.For("owner", "r1", "lead", context);
                if (attempt == 3)
                {
                    next(JsonElement.Parse("""{"queries":[{"limit":3}]}"""));
                    return ValueTask.CompletedTask;
                }
            }
            next();
            return ValueTask.CompletedTask;
        }
        ToolApproval? Lookup(ToolContext key)
        {
            if (attempt == 4 && ++checks == 2) return approved! with { Revision = "r2" };
            return approved;
        }
        var agent = Registry(probe, model, new(tool: [Confirm]) { ToolPolicy = new([probe.Name], Lookup) })
            .Get("lead").Definition;
        var path = Path.Join(_root.FullName, "db");
        var runner = new AgentRunner(await SqliteAgentStore.OpenAsync(path, Token));
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        for (int i = 0; i < 4; i++) await runner.RunAsync(agent, thread.Id, "check", Token);
        var reopened = await SqliteAgentStore.OpenAsync(path, Token);
        var snapshot = await reopened.ReadAsync(thread.Id, Token);
        var receipts = snapshot.Runs.Select(r => snapshot.Invocations.Single(i => i.RunId == r.Id && i.Call.CallId == "repeat")).ToArray();
        Assert.Equal([InvocationStatus.Succeeded, InvocationStatus.Rejected, InvocationStatus.Rejected,
            InvocationStatus.Uncertain], receipts.Select(i => i.Status));
        Assert.Equal(receipts[0].RunId, Assert.Single(probe.Calls).RunId);
        Assert.Equal(RunFailure.Rejected, (await new AgentRunner(reopened).RunAsync(agent, thread.Id, "stop", Token)).Run.Failure);
        Assert.Equal(11, model.Requests.Length);
    }
}
