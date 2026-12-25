using System.Text.Json;
using System.Text.Json.Nodes;
using AgentFletch.ChatFixture;
using AgentFletch.WebSockets;

namespace AgentFletch.ChatFixtureTests;

public partial class WebSocketTests
{
    [Fact(Timeout = 30000)]
    public async Task IdleCommandsAndSessionPermissions()
    {
        await using var server = await ChatServer.StartAsync([], TestContext.Current.CancellationToken);
        using var http = Loopback.Connect(server.Endpoint);
        using var model = Loopback.Adapt(http);
        var store = new InMemoryAgentStore();
        var id = (await store.CreateThreadAsync("fixture", Token)).Id;
        await using var host = await LoopbackHost.StartAsync(Dispatcher(store, model, new()), id, _secret, Token);
        using var viewer = await Connect(host.Endpoint);
        await using var child = new StdioTests.Child(server);

        async Task<Guid> Exercise(ITraceClient client, Func<string, ValueTask> send)
        {
            foreach (var mode in new[] { "all", "one-at-a-time" })
            {
                foreach (var type in new[] { "set_steering_mode", "set_follow_up_mode" })
                {
                    await send(JsonSerializer.Serialize(new { type, mode }));
                    var response = await client.Until("response");
                    Assert.True(response.GetProperty("success").GetBoolean());
                    Assert.Equal(type, response.GetProperty("command").GetString());
                    Assert.False(response.TryGetProperty("id", out _));
                }
                var state = await client.Command("get_state", mode);
                Assert.Equal(mode, state.GetProperty("steeringMode").GetString());
                Assert.Equal(mode, state.GetProperty("followUpMode").GetString());
            }
            await send("""{"type":"prompt","id":"image","message":"test","images":[{}]}""");
            var failure = await client.Until("response");
            Assert.False(failure.GetProperty("success").GetBoolean());
            Assert.Equal("image", failure.GetProperty("id").GetString());
            await client.Command("get_last_assistant_text", "unsupported", success: false);
            await client.Command("steer", "idle", "test", success: false);
            await client.Command("follow_up", "later", "test", success: false);
            return (await client.Command("get_state", "before")).GetProperty("sessionId").GetGuid();
        }

        var original = await Exercise(child, text => child.Send(text + "\n"));
        Assert.Equal(id, await Exercise(viewer, viewer.Send));
        Assert.True(JsonNode.DeepEquals(Normalize(child.Trace), Normalize(viewer.Trace)));
        Assert.False((await child.Command("new_session", "new")).GetProperty("cancelled").GetBoolean());
        Assert.NotEqual(original, (await child.Command("get_state", "after")).GetProperty("sessionId").GetGuid());
        await viewer.Command("new_session", "new", success: false);
        Assert.Equal(id, (await viewer.Command("get_state", "after")).GetProperty("sessionId").GetGuid());
        await child.Finish();
        Assert.Empty(server.Requests);
    }
}
