using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public partial class RestartTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Probe(string directory, string phase) : ITool<string, string>
    {
        public string Name => "echo";
        public string Description => "Record a local test effect.";
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            await File.AppendAllTextAsync(Path.Combine(directory, "effects"), input, cancellationToken);
            if (phase == "executing")
                await PauseAsync(directory);
            return input;
        }
    }

    private static async Task PauseAsync(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "ready"), "");
        await Task.Delay(TimeSpan.FromSeconds(45), Token);
        throw new TimeoutException("Parent did not stop the child.");
    }

    private sealed class StopAtCheckpoint(SqliteAgentStore store, string directory, string phase) : IHandoffStore
    {
        public ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token) =>
            store.CreateHandoffThreadAsync(agentId, token);
        public async ValueTask<AgentThread?> TryCommitHandoffAsync(Run run, long revision, HandoffChange change, CancellationToken token)
        {
            var thread = await store.TryCommitHandoffAsync(run, revision, change, token);
            if (phase == "published")
                await PauseAsync(directory);
            return thread;
        }
        public async ValueTask<InputClaim?> TryStartContinuationAsync(Guid id, Guid source, long revision, CancellationToken token)
        {
            var claim = await store.TryStartContinuationAsync(id, source, revision, token);
            if (phase == "admitted")
                await PauseAsync(directory);
            return claim;
        }
        public Action<bool>? ClaimCheckpoint { get; init; }
        public async ValueTask<InputClaim?> StartNextAsync(Guid id, long revision, QueueModes modes, RunLimits limits, CancellationToken token)
        {
            ClaimCheckpoint?.Invoke(false);
            var claim = await store.StartNextAsync(id, revision, modes, limits, token);
            ClaimCheckpoint?.Invoke(true);
            return claim;
        }
        public ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final, QueueMode mode, RunLimits limits, CancellationToken token) =>
            store.SteerAsync(run, revision, final, mode, limits, token);
        public ValueTask<QueuedInput> EnqueueAsync(Guid id, string agent, QueuedInputKind kind, string text, string? command,
            RunLimits limits, CancellationToken token) => store.EnqueueAsync(id, agent, kind, text, command, limits, token);
        public ValueTask<QueuedInput> EnqueueAsync(Guid id, string agent, QueuedInputKind kind, string text, string? command,
            RunLimits limits, QueueCondition condition, CancellationToken token) =>
            store.EnqueueAsync(id, agent, kind, text, command, limits, condition, token);
        public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid id, CancellationToken token) =>
            store.ClearQueueAsync(id, token);
        public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid id, QueueCondition condition, CancellationToken token) =>
            store.ClearQueueAsync(id, condition, token);
        public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken token) =>
            store.CreateThreadAsync(agentId, token);
        public ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken token) =>
            store.ReadAsync(threadId, token);
        public ValueTask<AgentThread> StartRunAsync(Run run, long revision, CancellationToken token) =>
            store.StartRunAsync(run, revision, token);
        public async ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long revision,
            string callId, CancellationToken token)
        {
            if (phase == "pending")
                await PauseAsync(directory);
            var lease = await store.BeginToolAsync(threadId, runId, revision, callId, token);
            if (phase == "dispatch")
                await PauseAsync(directory);
            return lease;
        }

        public async ValueTask<AgentThread> CommitAsync(Run run, long revision,
            ImmutableArray<AgentMessage> messages, CancellationToken token)
        {
            if (phase == "filesystem" && messages.Any(m => m.Role == MessageRole.Tool))
            {
                Assert.False(Assert.Single(messages.SelectMany(m => m.Content).OfType<ToolResultBlock>()).IsError);
                await PauseAsync(directory);
            }
            var thread = await store.CommitAsync(run, revision, messages, token);
            if (phase == "result" && messages.Any(m => m.Role == MessageRole.Tool))
                await PauseAsync(directory);
            return thread;
        }
    }

    [Fact]
    public async Task DrainAdmissionEndsAtFirstDurableClaim()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = await SqliteAgentStore.OpenAsync(directory.FullName, Token);
            var reply = new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, "done")
                { FinishReason = ChatFinishReason.Stop }]);
            using var model = new ScriptedChatClient(reply, reply);
            var agent = new AgentDefinition("lead", "", model);
            var runner = new AgentRunner(store);
            var id = (await store.CreateThreadAsync(agent.Id, Token)).Id;
            await using (var stream = runner.StreamAsync(agent, id, "initial", Token).GetAsyncEnumerator(Token))
            {
                Assert.True(await stream.MoveNextAsync());
                foreach (var text in new[] { "first", "second" })
                    await runner.EnqueueAsync(agent, id, QueuedInputKind.FollowUp, text, cancellationToken: Token);
            }

            foreach (var cancelAfterCommit in new[] { false, true })
            {
                using var admission = new CancellationTokenSource();
                var probe = new StopAtCheckpoint(store, directory.FullName, "claim")
                {
                    ClaimCheckpoint = committed => { if (committed == cancelAfterCommit) admission.Cancel(); }
                };
                var drain = new AgentRunner(probe).DrainAsync(agent, id, Token, admission.Token);
                if (!cancelAfterCommit)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain.ToListAsync(Token).AsTask());
                    var paused = await store.ReadAsync(id, Token);
                    Assert.Single(paused.Runs);
                    Assert.Equal(["first", "second"], paused.PendingInputs.Select(item => item.Text));
                    Assert.Empty(model.Requests);
                }
                else
                {
                    var events = await drain.ToListAsync(Token);
                    Assert.Equal(2, events.OfType<RunStarted>().Count());
                    var settled = await store.ReadAsync(id, Token);
                    Assert.Empty(settled.PendingInputs);
                    Assert.Equal(["first", "second"], settled.Runs.Skip(1).Select(run => run.Input));
                    Assert.All(settled.Runs.Skip(1), run => Assert.Equal(RunStatus.Completed, run.Status));
                    Assert.Equal(2, model.Requests.Length);
                }
            }
        }
        finally { directory.Delete(true); }
    }

    private static async Task ChildAsync(string directory, string phase, Guid threadId)
    {
        var store = await SqliteAgentStore.OpenAsync(directory, Token);
        var runner = new AgentRunner(new StopAtCheckpoint(store, directory, phase));
        using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
            [new TextContent("checking"), new FunctionCallContent("a", "echo", new Dictionary<string, object?>
                { ["input"] = "once" }), new FunctionCallContent("b", "echo", new Dictionary<string, object?>
                { ["input"] = "never" })]) { FinishReason = ChatFinishReason.ToolCalls }]));
        await runner.RunAsync(new AgentDefinition("id", "rules", model, [new Probe(directory, phase)]),
            threadId, "ask", Token);
        Assert.Fail("Expected a crash boundary.");
    }

    [Fact(Timeout = 30000)]
    public async Task CancellationHoldsLeaseUntilToolSettles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var gate = new ChatBarrier();
            var tool = new GatedTool(gate);
            var owner = await SqliteAgentStore.OpenAsync(directory.FullName, Token);
            var reader = await SqliteAgentStore.OpenAsync(directory.FullName, Token);
            var runner = new AgentRunner(owner);
            using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent("a", "echo", new Dictionary<string, object?> { ["input"] = "once" })])
                { FinishReason = ChatFinishReason.ToolCalls, RawRepresentation = "private-provider-marker" }]));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var thread = await runner.CreateThreadAsync("id", Token);
            var agent = new AgentDefinition("id", "rules", model, [tool]);
            var pending = runner.StreamAsync(agent, thread.Id, "ask", stop.Token).ToListAsync(Token).AsTask();
            try
            {
                await gate.Entered.WaitAsync(Token);
                await stop.CancelAsync();
                var live = await reader.ReadAsync(thread.Id, Token);
                Assert.Equal(InvocationStatus.Executing, Assert.Single(live.Invocations).Status);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new AgentRunner(reader).RunAsync(agent, thread.Id, "busy", Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    reader.RecoverInterruptedRunAsync(thread.Id, live.Runs[0].Id, live.Thread.Revision, Token).AsTask());
                Assert.False(pending.IsCompleted);
            }
            finally { gate.Release(); }
            var events = await pending.WaitAsync(Token);
            Assert.Single(events.OfType<ToolStarted>());
            Assert.Single(events.OfType<ToolEnded>());
            Assert.Equal(RunStatus.Cancelled, Assert.Single(events.OfType<RunEnded>()).Result.Run.Status);
            Assert.IsType<RunEnded>(events[^1]);
            Assert.Equal(1, tool.Count);
            var after = await reader.ReadAsync(thread.Id, Token);
            Assert.Null(after.Thread.ActiveRunId);
            Assert.Equal(InvocationStatus.Uncertain, Assert.Single(after.Invocations).Status);
            Assert.Empty(directory.GetFiles("*.lease"));
            foreach (var file in directory.GetFiles())
                Assert.DoesNotContain("private-provider-marker", File.ReadAllText(file.FullName));
        }
        finally { directory.Delete(true); }
    }

    private sealed class GatedTool(ChatBarrier gate) : ITool<string, string>
    {
        public int Count { get; private set; }
        public string Name => "echo";
        public string Description => "Wait for manual release.";
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Count++;
            await gate.WaitAsync(CancellationToken.None);
            return input;
        }
    }

    [Fact(Timeout = 120000)]
    public async Task HandoffCrashDoesNotRepeatAdmission()
    {
        var token = TestContext.Current.CancellationToken;
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_CHILD") is { } child)
        {
            var args = child.Split('|', 3);
            var store = await SqliteAgentStore.OpenAsync(args[2], token);
            using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent("switch", "transfer_to_agent", new Dictionary<string, object?>
                {
                    ["targetId"] = "b",
                    ["brief"] = new { objective = "go", relevantContext = "x", priorDecisions = "none", constraints = "local", expectedResult = "ok" }
                })]) { FinishReason = ChatFinishReason.ToolCalls }]));
            var a = new AgentDefinition("a", "", model);
            var registry = new AgentRegistry([new(a, ["b"]), new(new("b", "", model))]);
            var runner = new AgentRunner(new StopAtCheckpoint(store, args[2], args[0]), registry, [new("a", "b")]);
            await runner.RunAsync(a, Guid.Parse(args[1]), "go", token);
            Assert.Fail("Missed crash point.");
        }

        foreach (var phase in new[] { "pending", "dispatch", "result", "published", "admitted" })
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                var store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
                var id = (await store.CreateHandoffThreadAsync("a", token)).Id;
                using var process = StartChild(folder.FullName, phase, id, nameof(HandoffCrashDoesNotRepeatAdmission));
                var output = process.StandardOutput.ReadToEndAsync(token);
                try
                {
                    while (!File.Exists(Path.Combine(folder.FullName, "ready")))
                    {
                        if (process.HasExited)
                            Assert.Fail(await output);
                        await Task.Delay(25, token);
                    }
                    var live = await store.ReadAsync(id, token);
                    if (live.Thread.ActiveRunId is Guid active)
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            store.RecoverInterruptedRunAsync(id, active, live.Thread.Revision, token).AsTask());
                }
                finally
                {
                    if (!process.HasExited)
                        process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                var reopened = await SqliteAgentStore.OpenAsync(folder.FullName, token);
                var before = await reopened.ReadAsync(id, token);
                var source = before.Runs[0].Id;
                if (before.Thread.ActiveRunId is Guid abandoned)
                    await reopened.RecoverInterruptedRunAsync(id, abandoned, before.Thread.Revision, token);
                var after = await reopened.ReadAsync(id, token);
                Assert.Null(after.Thread.ActiveRunId);
                Assert.Equal(phase switch
                {
                    "pending" => InvocationStatus.Rejected,
                    "dispatch" => InvocationStatus.Uncertain,
                    _ => InvocationStatus.Succeeded
                }, Assert.Single(after.Invocations).Status);
                using var client = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, "ok")
                    { FinishReason = ChatFinishReason.Stop }]));
                var registry = new AgentRegistry([new(new("a", "", client), ["b"]), new(new("b", "", client))]);
                var runner = new AgentRunner(reopened, registry, [new("a", "b")]);
                if (phase is "published" or "admitted")
                {
                    Assert.Equal("b", after.Thread.AgentId);
                    Assert.Equal(phase == "published", after.Handoffs!.Pending != null);
                    var events = await runner.ResumeHandoffAsync(id, source, token).ToListAsync(token);
                    Assert.Equal(phase == "published" ? 1 : 0, events.OfType<RunStarted>().Count());
                    Assert.Empty(await runner.ResumeHandoffAsync(id, source, token).ToListAsync(token));
                    Assert.Equal(2, (await reopened.ReadAsync(id, token)).Runs.Length);
                }
                else
                {
                    Assert.Equal("a", after.Thread.AgentId);
                    Assert.Empty(after.Handoffs!.Changes);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        runner.ResumeHandoffAsync(id, source, token).ToListAsync(token).AsTask());
                }
                Assert.Equal(phase == "published" ? 1 : 0, client.Requests.Length);
            }
            finally { folder.Delete(true); }
        }
    }

    private static Process StartChild(string directory, string phase, Guid id, string method) =>
        Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(RestartTests).Assembly.Location, "-method", $"{typeof(RestartTests).FullName}.{method}" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            Environment = { ["AGENTFLETCH_TEST_CHILD"] = $"{phase}|{id}|{directory}" }
        })!;

    [Fact(Timeout = 120000)]
    public async Task RecoveryRequiresDeadOwnerAndNeverReplays()
    {
        // Run just this test in a child, with the same installed runtime and fixture.
        if (Environment.GetEnvironmentVariable("AGENTFLETCH_TEST_CHILD") is { } child)
        {
            var args = child.Split('|', 3);
            await ChildAsync(args[2], args[0], Guid.Parse(args[1]));
            return;
        }

        foreach (var phase in new[] { "pending", "executing", "result" })
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var directory = Directory.CreateTempSubdirectory();
            try { await CrashAsync(directory.FullName, phase); }
            finally { directory.Delete(true); }
        }
    }

    private static async Task CrashAsync(string directory, string phase)
    {
        var store = await SqliteAgentStore.OpenAsync(directory, Token);
        var thread = await store.CreateThreadAsync("id", Token);
        using var process = StartChild(directory, phase, thread.Id, nameof(RecoveryRequiresDeadOwnerAndNeverReplays));
        var output = process.StandardOutput.ReadToEndAsync(Token);
        ThreadSnapshot active;
        try
        {
            while (!File.Exists(Path.Combine(directory, "ready")))
            {
                if (process.HasExited)
                    Assert.Fail(await output);
                await Task.Delay(25, Token);
            }
            await store.EnqueueAsync(thread.Id, "id", QueuedInputKind.FollowUp, "continue", "q", new(), Token);
            active = await store.ReadAsync(thread.Id, Token);
            var run = Assert.Single(active.Runs);
            Assert.Equal(phase switch
            {
                "pending" => InvocationStatus.Pending,
                "executing" => InvocationStatus.Executing,
                _ => InvocationStatus.Succeeded
            }, active.Invocations[0].Status);
            Assert.Equal(InvocationStatus.Pending, active.Invocations[1].Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.RecoverInterruptedRunAsync(thread.Id, run.Id, active.Thread.Revision, Token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.CommitAsync(run, active.Thread.Revision, [], Token).AsTask());
            await store.CreateThreadAsync("independent", Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }

        var reopened = await SqliteAgentStore.OpenAsync(directory, Token);
        var revision = active.Thread.Revision;
        var runId = active.Runs.Single().Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.StartRunAsync(new(Guid.NewGuid(), thread.Id, "busy", RunStatus.Created), revision, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.RecoverInterruptedRunAsync(thread.Id, runId, revision - 1, Token).AsTask());
        await reopened.RecoverInterruptedRunAsync(thread.Id, runId, revision, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RecoverInterruptedRunAsync(thread.Id, runId, revision, Token).AsTask());
        var after = await store.ReadAsync(thread.Id, Token);
        Assert.Null(after.Thread.ActiveRunId);
        Assert.Equal(RunStatus.Interrupted, Assert.Single(after.Runs).Status);
        Assert.Equal(phase switch
        {
            "pending" => InvocationStatus.Rejected,
            "executing" => InvocationStatus.Uncertain,
            _ => InvocationStatus.Succeeded
        }, after.Invocations[0].Status);
        Assert.Equal(InvocationStatus.Rejected, after.Invocations[1].Status);
        Assert.Equal(phase != "result", after.Invocations[0].Result!.IsError);
        if (phase == "result")
            Assert.Equal("once", after.Invocations[0].Result!.Details!.Value.GetString());
        Assert.Equal(["a", "b"], after.Messages.SelectMany(m => m.Content)
            .OfType<ToolResultBlock>().Select(r => r.CallId));
        using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant,
            "done") { FinishReason = ChatFinishReason.Stop }]));
        var agent = new AgentDefinition("id", "rules", model, [new Probe(directory, "next")]);
        Assert.Equal(phase == "result" ? 1 : 2, after.Messages[^1].Content.Length);
        await CheckRecoveredHistoryAsync(reopened, agent, after);
        Assert.Equal("continue", Assert.Single(after.PendingInputs).Text);
        Assert.Empty(model.Requests);
        var resumed = await new AgentRunner(reopened).DrainAsync(agent, thread.Id, Token).ToListAsync(Token);
        var next = Assert.Single(resumed.OfType<RunEnded>()).Result;
        Assert.Empty((await store.ReadAsync(thread.Id, Token)).PendingInputs);
        Assert.Equal(RunStatus.Completed, next.Run.Status);
        Assert.Single(model.Requests);
        var effects = Path.Combine(directory, "effects");
        Assert.Equal(phase == "pending" ? "" : "once", File.Exists(effects) ? File.ReadAllText(effects) : "");
    }

    private static async Task CheckRecoveredHistoryAsync(SqliteAgentStore store, AgentDefinition agent, ThreadSnapshot snapshot)
    {
        var host = new PiDispatcher(store, agent, new("openai-responses", "fixture", "script"));
        await using var client = await host.AttachAsync(snapshot.Thread.Id, Token);
        await client.DispatchAsync("""{"type":"get_messages"}"""u8.ToArray(), Token);
        var response = JsonElement.Parse((await client.ReadAllAsync(Token).FirstAsync(Token)).Span);
        Assert.True(response.GetProperty("success").GetBoolean());
        var history = response.GetProperty("data").GetProperty("messages");
        Assert.Equal(4, history.GetArrayLength());
        Assert.Equal("user", history[0].GetProperty("role").GetString());
        Assert.Equal("assistant", history[1].GetProperty("role").GetString());
        for (int i = 0; i < 2; i++)
        {
            var expected = snapshot.Invocations[i].Result!;
            var actual = history[i + 2];
            Assert.Equal("toolResult", actual.GetProperty("role").GetString());
            Assert.Equal(expected.CallId, actual.GetProperty("toolCallId").GetString());
            Assert.Equal(expected.Name, actual.GetProperty("toolName").GetString());
            Assert.Equal(expected.IsError, actual.GetProperty("isError").GetBoolean());
            Assert.Equal(expected.Text, actual.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal(expected.Details.HasValue, actual.TryGetProperty("details", out var details));
            if (expected.Details is { } value)
                Assert.True(JsonElement.DeepEquals(value, details));
        }
        await client.DispatchAsync("""{"type":"get_state"}"""u8.ToArray(), Token);
        var state = JsonElement.Parse((await client.ReadAllAsync(Token).FirstAsync(Token)).Span).GetProperty("data");
        Assert.Equal(history.GetArrayLength(), state.GetProperty("messageCount").GetInt32());
        Assert.False(state.GetProperty("isStreaming").GetBoolean());
        Assert.Equal(1, state.GetProperty("pendingMessageCount").GetInt32());
    }
}
