using System.ClientModel;
using AgentFletch.ChatFixture;
using Microsoft.Extensions.AI;

namespace AgentFletch.ChatFixtureTests;

public class AdapterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TextDeltasAndUsageSurviveAdapter()
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Text)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        var updates = await client.GetStreamingResponseAsync("hello", cancellationToken: Token).ToListAsync(Token);
        Assert.Equal(["Hello", " world"], updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        var response = updates.ToChatResponse();
        Assert.Equal("Hello world", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(5, response.Usage?.TotalTokenCount);
        Assert.True(Assert.Single(server.Requests).GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolResultPairsWithOriginalCall(bool stream)
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Tool), new(Reply.Text)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        List<ChatMessage> messages = [new(ChatRole.User, "city")];
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string city) => city, "lookup")] };
        var first = stream
            ? await client.GetStreamingResponseAsync(messages, options, Token).ToChatResponseAsync(cancellationToken: Token)
            : await client.GetResponseAsync(messages, options, Token);
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        var call = Assert.Single(Assert.Single(first.Messages).Contents.OfType<FunctionCallContent>());
        Assert.Equal("call_fixture", call.CallId);
        Assert.Equal("lookup", call.Name);
        Assert.Equal("Lima", call.Arguments!["city"]?.ToString());
        var initial = Assert.Single(server.Requests);
        Assert.Equal("lookup", initial.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Single(initial.GetProperty("messages").EnumerateArray());

        messages.AddRange(first.Messages);
        messages.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Peru")]));
        var final = await client.GetResponseAsync(messages, cancellationToken: Token);
        Assert.Equal("Hello world", final.Text);
        Assert.Equal(2, server.Requests.Length);
        var history = server.Requests[1].GetProperty("messages");
        Assert.Equal(3, history.GetArrayLength());
        Assert.Equal(call.CallId, history[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("tool", history[2].GetProperty("role").GetString());
        Assert.Equal(call.CallId, history[2].GetProperty("tool_call_id").GetString());
        Assert.Contains("Peru", history[2].GetProperty("content").GetRawText());
    }

    [Theory]
    [InlineData(Reply.RateLimit, 429)]
    [InlineData(Reply.Error, 500)]
    public async Task ErrorsPropagateOnce(Reply reply, int status)
    {
        await using var server = await ChatServer.StartAsync([new(reply)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        var error = await Assert.ThrowsAnyAsync<ClientResultException>(() => client.GetResponseAsync("fail", cancellationToken: Token));
        Assert.Equal(status, error.Status);
        Assert.Single(server.Requests);
    }

    [Fact(Timeout = 10000)]
    public async Task CancelPendingProviderCall()
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, gate)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var client = Loopback.Adapt(http);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = client.GetStreamingResponseAsync("wait", cancellationToken: cancel.Token).ToListAsync(cancel.Token).AsTask();
        await gate.Entered.WaitAsync(Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await gate.Canceled.WaitAsync(Token);
    }
}
