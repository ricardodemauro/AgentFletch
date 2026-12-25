using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AgentFletch.ChatFixture;

namespace AgentFletch.ChatFixtureTests;

public class HttpTests
{
    private const string Path = "/v1/chat/completions";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, bool stream = false) =>
        client.PostAsJsonAsync(Path, new { model = ChatServer.Model, messages = new[] { new { role = "user", content = "hello" } }, stream }, Token);

    [Theory]
    [InlineData("http://example.org/v1")]
    [InlineData("http://0.0.0.0/v1")]
    [InlineData("http://127.0.0.1@example.org/v1")]
    [InlineData("http://127.0.0.1/v1?host=other")]
    public void RejectUnsafeEndpointBeforeConnecting(string url) =>
        Assert.Throws<ArgumentException>(() => Loopback.Connect(new Uri(url)));

    [Theory]
    [InlineData(Reply.Text, "stop")]
    [InlineData(Reply.Tool, "tool_calls")]
    public async Task FramesMatchCompleteMessage(Reply reply, string reason)
    {
        await using var server = await ChatServer.StartAsync([new(reply), new(reply)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var json = await PostAsync(http);
        Assert.Equal("application/json", json.Content.Headers.ContentType?.MediaType);
        var body = await json.Content.ReadFromJsonAsync<JsonElement>(Token);
        var choice = body.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        Assert.Equal(reason, choice.GetProperty("finish_reason").GetString());
        Assert.Equal(5, body.GetProperty("usage").GetProperty("total_tokens").GetInt32());

        using var sse = await PostAsync(http, true);
        Assert.Equal("text/event-stream", sse.Content.Headers.ContentType?.MediaType);
        var frames = (await sse.Content.ReadAsStringAsync(Token)).Split("\n\n");
        Assert.Equal(7, frames.Length);
        Assert.Empty(frames[^1]);
        Assert.Equal("data: [DONE]", frames[^2]);
        var chunks = frames[..^2].Select(frame =>
        {
            Assert.StartsWith("data: ", frame);
            return JsonSerializer.Deserialize<JsonElement>(frame[6..]);
        }).ToArray();
        JsonElement Delta(int index) => chunks[index].GetProperty("choices")[0].GetProperty("delta");
        Assert.Equal("assistant", Delta(0).GetProperty("role").GetString());
        Assert.Equal(reason, chunks[3].GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        Assert.Empty(chunks[4].GetProperty("choices").EnumerateArray());
        Assert.Equal(body.GetProperty("usage").GetRawText(), chunks[4].GetProperty("usage").GetRawText());
        if (reply == Reply.Tool)
        {
            var complete = message.GetProperty("tool_calls")[0];
            var start = Delta(1).GetProperty("tool_calls")[0];
            var end = Delta(2).GetProperty("tool_calls")[0];
            Assert.Equal(complete.GetProperty("id").GetString(), start.GetProperty("id").GetString());
            static string? Args(JsonElement call) => call.GetProperty("function").GetProperty("arguments").GetString();
            Assert.Equal("{\"city\":", Args(start));
            Assert.Equal(Args(complete), Args(start) + Args(end));
        }
        else
        {
            Assert.Equal(message.GetProperty("content").GetString(),
                Delta(1).GetProperty("content").GetString() + Delta(2).GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task FaultsConsumeOneStepEach()
    {
        await using var server = await ChatServer.StartAsync([
            new(Reply.RateLimit), new(Reply.Error), new(Reply.Malformed), new(Reply.Truncated), new(Reply.Disconnect)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        using var limited = await PostAsync(http);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var error = await PostAsync(http);
        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        using var malformed = await PostAsync(http, true);
        Assert.EndsWith("data: {invalid}\n\n", await malformed.Content.ReadAsStringAsync(Token));
        using var truncated = await PostAsync(http, true);
        Assert.EndsWith("data: {\"choices\":[", await truncated.Content.ReadAsStringAsync(Token));
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync(http));
        Assert.Equal(5, server.Requests.Length);
    }

    [Fact]
    public async Task RejectInvalidAndOversizedBodiesWithoutAdvancing()
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Text)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        foreach (var body in new[] { "{", "{}", """{"model":42,"messages":[]}""", """{"model":"fixture-model","messages":[],"stream":1}""" })
        {
            using var bad = await http.PostAsync(Path, new StringContent(body), Token);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        using var large = await http.PostAsync(Path, new StringContent(new string(' ', ChatServer.MaxBytes + 1)), Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        Assert.Empty(server.Requests);
        using var ok = await PostAsync(http);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var exhausted = await PostAsync(http);
        Assert.Equal(HttpStatusCode.Conflict, exhausted.StatusCode);
        Assert.Single(server.Requests);
    }

    [Fact(Timeout = 10000)]
    public async Task ParallelServersAreIndependentAndReleasePorts()
    {
        var gate = new ResponseGate();
        await using var other = await ChatServer.StartAsync([new(Reply.Error)], Token);
        using var second = Loopback.Connect(other.Endpoint);
        int port;
        await using (var server = await ChatServer.StartAsync([new(Reply.Text, gate)], Token))
        {
            port = server.Endpoint.Port;
            Assert.NotEqual(other.Endpoint.Port, port);
            using var first = Loopback.Connect(server.Endpoint);
            var blocked = PostAsync(first);
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Empty(other.Requests);
            using var error = await PostAsync(second, true);
            Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
            Assert.False(blocked.IsCompleted);
            Assert.False(Assert.Single(server.Requests).GetProperty("stream").GetBoolean());
            Assert.True(Assert.Single(other.Requests).GetProperty("stream").GetBoolean());
            gate.Release();
            using var result = await blocked;
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
    }

    [Fact(Timeout = 10000)]
    public async Task StoppingCancelsUnreleasedGate()
    {
        var gate = new ResponseGate();
        var server = await ChatServer.StartAsync([new(Reply.Text, gate)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        var blocked = PostAsync(http);
        await using (server)
        {
            await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        }

        await gate.Canceled.WaitAsync(Token);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => blocked);
    }

    [Fact]
    public async Task DelayedReplyCompletesAndAbsoluteDestinationsAreBlocked()
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Delay)], Token);
        using var http = Loopback.Connect(server.Endpoint);
        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetAsync("https://example.invalid/", Token));
        using var response = await PostAsync(http);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
