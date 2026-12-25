using System.Text.Json;
using System.Text.Json.Nodes;
using AgentFletch.ChatFixture;
using AgentFletch.Storage.Sqlite;
using AgentFletch.WebSockets;

namespace AgentFletch.ChatFixtureTests;

public partial class WebSocketTests
{
    [Theory(Timeout = 45000)]
    [InlineData("early", null)]
    [InlineData("deny", null)]
    [InlineData("deny", "steer")]
    [InlineData("fault", "steer")]
    [InlineData("model-deny", "steer")]
    [InlineData("wait", "steer")]
    [InlineData("wait", "follow_up")]
    [InlineData("deny", "follow_up")]
    [InlineData("tool", "steer")]
    [InlineData("inherited", "steer")]
    [InlineData("nonfinite", "steer")]
    public async Task TurnBoundaryParity(string scenario, string? queue)
    {
        var token = TestContext.Current.CancellationToken;
        bool queued = queue != null, followUp = queue == "follow_up", tool = scenario is "tool" or "inherited" or "nonfinite";
        bool abort = scenario is "early" or "wait";
        var first = new ResponseGate();
        var second = new ResponseGate();
        var reply = tool ? Reply.Tool : Reply.Text;
        await using var server = await ChatServer.StartAsync([new(reply, first), new(reply, second)], token);

        async Task Exercise(ITraceClient client, ResponseGate gate, string directory)
        {
            await client.Command("get_state", "s");
            await client.Command("prompt", "p", queued ? "start" : scenario);
            if (queued)
            {
                await gate.Entered.WaitAsync(token);
                await client.Until("message_start");
                await client.Until("message_start");
                await client.Command(queue!, "q", tool ? "deny" : scenario);
                await client.Command("follow_up", "later", "retain");
                gate.Release();
            }
            if (scenario == "wait")
                while (!File.Exists(Path.Combine(directory, "waiting")))
                    await Task.Delay(10, token);
            if (abort)
                await client.Command("abort", "a");
            else
                await client.Until("agent_settled");
            await client.Command("get_messages", "history");
        }

        await using var child = new StdioTests.Child(server, boundary: scenario);
        await Exercise(child, first, child.DirectoryPath);
        await child.Finish();
        var disk = await SqliteAgentStore.OpenAsync(child.DirectoryPath, token);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var http = Loopback.Connect(server.Endpoint);
            using var model = Loopback.Adapt(http);
            var memory = new InMemoryAgentStore();
            var id = (await memory.CreateThreadAsync("fixture", token)).Id;
            var dispatcher = BoundaryFixture.Create(memory, model, directory.FullName, scenario);
            await using var host = await LoopbackHost.StartAsync(dispatcher, id, _secret, token);
            using var viewer = await Connect(host.Endpoint);
            await Exercise(viewer, second, directory.FullName);
            Assert.Equal(queued ? 2 : 0, server.Requests.Length);
            Assert.Equal((false, false), (File.Exists(child.Effects), File.Exists(Path.Combine(directory.FullName, "effects"))));
            Assert.True(JsonNode.DeepEquals(Normalize(child.Trace), Normalize(viewer.Trace)));
            foreach (var client in new ITraceClient[] { child, viewer })
            {
                var trace = client.Trace;
                Assert.DoesNotContain(trace, x => Type(x).StartsWith("tool_execution_", StringComparison.Ordinal));
                Assert.DoesNotContain("private fault", JsonSerializer.Serialize(trace));
                Assert.Equal(followUp ? 2 : 1, trace.Count(x => Type(x) == "agent_end"));
                Assert.Equal(queued ? 2 : 1, trace.Count(x => Type(x) == "turn_start"));
                Assert.Equal(queued ? 2 : 1, trace.Count(x => Type(x) == "turn_end"));
                Assert.Equal(abort, Assert.Single(trace, x => Type(x) == "agent_settled").GetProperty("aborted").GetBoolean());
                var last = trace.Skip(trace.FindLastIndex(x => Type(x) == "turn_start")).Take(8).ToArray();
                Assert.Equal(["turn_start", "message_start", "message_end", "message_start", "message_end",
                    "turn_end", "agent_end", "agent_settled"], last.Select(Type));
                var failed = last[4].GetProperty("message");
                Assert.Equal("assistant", failed.GetProperty("role").GetString());
                Assert.Equal(abort ? "aborted" : "error", failed.GetProperty("stopReason").GetString());
                Assert.Equal(abort ? "Operation aborted." : "Run failed.", failed.GetProperty("errorMessage").GetString());
                Assert.Equal(0, failed.GetProperty("usage").GetProperty("totalTokens").GetInt64());
                Assert.Empty(failed.GetProperty("content").EnumerateArray());
                Assert.True(JsonElement.DeepEquals(failed, last[5].GetProperty("message")));
                Assert.True(JsonElement.DeepEquals(failed, last[6].GetProperty("messages").EnumerateArray().Last()));
                var history = trace[^1].GetProperty("data").GetProperty("messages");
                Assert.Equal(queued ? tool ? 4 : 3 : 1, history.GetArrayLength());
                Assert.Equal("user", history.EnumerateArray().Last().GetProperty("role").GetString());
            }
            var diskId = child.Trace[0].GetProperty("data").GetProperty("sessionId").GetGuid();
            foreach (var snapshot in new[] { await disk.ReadAsync(diskId, token), await memory.ReadAsync(id, token) })
            {
                Assert.Null(snapshot.Thread.ActiveRunId);
                Assert.Equal(followUp ? 2 : 1, snapshot.Runs.Length);
                Assert.Equal(abort ? RunStatus.Cancelled : RunStatus.Failed, snapshot.Runs[^1].Status);
                Assert.Equal(abort ? null : RunFailure.Rejected, snapshot.Runs[^1].Failure);
                Assert.Equal(queued ? 1 : 0, snapshot.Runs.Sum(r => r.ModelCalls));
                Assert.Equal(queued ? tool ? 4 : 3 : 1, snapshot.Messages.Length);
                Assert.Equal(queued ? new[] { "retain" } : [], snapshot.PendingInputs.Select(i => i.Text));
                if (tool)
                {
                    var invocation = Assert.Single(snapshot.Invocations);
                    Assert.Equal(InvocationStatus.Rejected, invocation.Status);
                    Assert.True(invocation.Result!.IsError);
                }
                else
                    Assert.Empty(snapshot.Invocations);
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact(Timeout = 45000)]
    public async Task CompletedToolCapParity()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await ChatServer.StartAsync([new(Reply.Tool), new(Reply.Tool)], token);
        await using var child = new StdioTests.Child(server, boundary: "cap");
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var tool = new Lookup();
        var memory = new InMemoryAgentStore();
        var id = (await memory.CreateThreadAsync("fixture", token)).Id;
        var dispatcher = new AgentFletch.Protocol.PiDispatcher(memory,
            new("fixture", "", model, [tool], limits: new(maxModelCalls: 1)),
            new("openai-completions", "fixture", ChatServer.Model));
        await using var host = await LoopbackHost.StartAsync(dispatcher, id, _secret, token);
        using var viewer = await Connect(host.Endpoint);
        foreach (var client in new ITraceClient[] { child, viewer })
        {
            await client.Command("get_state", "s");
            await client.Command("prompt", "p", "start");
            await client.Until("agent_settled");
            var history = await client.Command("get_messages", "m");
            Assert.Single(client.Trace, x => Type(x) == "turn_start");
            var turn = Assert.Single(client.Trace, x => Type(x) == "turn_end");
            var end = Assert.Single(client.Trace, x => Type(x) == "agent_end");
            Assert.Equal("toolUse", turn.GetProperty("message").GetProperty("stopReason").GetString());
            Assert.True(JsonElement.DeepEquals(turn.GetProperty("message"), end.GetProperty("messages")[1]));
            Assert.Equal("toolUse", history.GetProperty("messages")[1].GetProperty("stopReason").GetString());
            Assert.Equal(3, history.GetProperty("messages").GetArrayLength());
            Assert.False(Assert.Single(client.Trace, x => Type(x) == "agent_settled").GetProperty("aborted").GetBoolean());
        }
        await child.Finish();
        Assert.True(JsonNode.DeepEquals(Normalize(child.Trace), Normalize(viewer.Trace)));
        Assert.Equal("Lima", await File.ReadAllTextAsync(child.Effects, token));
        Assert.Equal(1, tool.Calls);
        Assert.Equal(2, server.Requests.Length);
        var disk = await SqliteAgentStore.OpenAsync(child.DirectoryPath, token);
        var diskId = child.Trace[0].GetProperty("data").GetProperty("sessionId").GetGuid();
        foreach (var snapshot in new[] { await disk.ReadAsync(diskId, token), await memory.ReadAsync(id, token) })
        {
            Assert.Equal(RunFailure.Limit, Assert.Single(snapshot.Runs).Failure);
            Assert.Equal(InvocationStatus.Succeeded, Assert.Single(snapshot.Invocations).Status);
        }
    }
}
