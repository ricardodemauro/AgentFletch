using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentFletch.ChatFixture;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

namespace AgentFletch.ChatFixtureTests;

public class StdioTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Type(JsonElement item) => item.GetProperty("type").GetString()!;

    internal sealed class Child : IAsyncDisposable, ITraceClient
    {
        private readonly Process _process;
        private readonly Task<string> _errors;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        public string DirectoryPath => _directory.FullName;
        public string Effects => Path.Combine(DirectoryPath, "effects");
        public Stream Input => _process.StandardInput.BaseStream;
        public Stream Output => _process.StandardOutput.BaseStream;
        public List<JsonElement> Trace { get; } = [];

        public Child(ChatServer? server = null, bool block = false, bool split = false, string? boundary = null)
        {
            // Launch from each project's own output. The ASP.NET test host
            // resolves shared assemblies differently from the standalone sample.
            var project = server == null ? "AgentFletch.Stdio" : "AgentFletch.StdioFixture";
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var assembly = Path.GetFullPath(Path.Combine(output.FullName, "../../../../..",
                server == null ? "samples" : "tests", project, "bin", output.Parent!.Name, output.Name, project + ".dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { assembly }
            };
            if (server != null)
                start.ArgumentList.Add(server.Endpoint.AbsoluteUri);
            start.ArgumentList.Add(DirectoryPath);
            if (block)
                start.ArgumentList.Add("block");
            if (split)
                start.ArgumentList.Add("split");
            if (boundary != null)
                start.ArgumentList.Add(boundary);
            _process = Process.Start(start)!;
            _errors = _process.StandardError.ReadToEndAsync(Token);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
                _process.Kill(true);
            await _process.WaitForExitAsync(CancellationToken.None);
            _process.Dispose();
            _directory.Delete(true);
        }

        public async Task<string> Exit(int code)
        {
            await _process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(14), Token);
            var errors = await _errors;
            Assert.True(_process.ExitCode == code, errors);
            Assert.StartsWith("Session ", errors);
            Assert.DoesNotContain("fixture-only", errors);
            return errors;
        }

        private async Task<JsonElement?> Read()
        {
            using var record = new MemoryStream();
            var b = new byte[1];
            while (await Output.ReadAsync(b, Token) != 0)
            {
                if (b[0] == 10)
                {
                    var item = JsonElement.Parse(new UTF8Encoding(false, true).GetString(record.ToArray()));
                    Assert.Equal(JsonValueKind.Object, item.ValueKind);
                    Trace.Add(item);
                    return item;
                }
                Assert.NotEqual(13, b[0]);
                record.WriteByte(b[0]);
            }
            Assert.Equal(0, record.Length);
            return null;
        }

        public async Task<JsonElement> Until(string type)
        {
            while (await Read() is { } item)
                if (Type(item) == type)
                    return item;
            throw new EndOfStreamException(await _errors);
        }

        public async Task Finish(int code = 0)
        {
            Input.Close();
            while (await Read() != null) { }
            await Exit(code);
        }

        public ValueTask Send(string data) => Input.WriteAsync(Encoding.UTF8.GetBytes(data), Token);

        public async Task<JsonElement> Command(string type, string id, string? message = null, bool success = true)
        {
            await Send((message == null ? JsonSerializer.Serialize(new { type, id }) :
                JsonSerializer.Serialize(new { type, id, message })) + "\n");
            var response = await Until("response");
            Assert.Equal(type, response.GetProperty("command").GetString());
            Assert.Equal(id, response.GetProperty("id").GetString());
            Assert.Equal(success, response.GetProperty("success").GetBoolean());
            return response.TryGetProperty("data", out var data) ? data : default;
        }
    }

    [Fact(Timeout = 45000)]
    public async Task StandaloneBinaryFramingAndRecovery()
    {
        await using var child = new Child();
        await child.Send("bad\n{\"type\":\"get_state\",\"id\":\"");
        await child.Input.WriteAsync(new byte[] { 0xff }, TestContext.Current.CancellationToken);
        await child.Send("\"}\n");
        const string state = "{\"type\":\"get_state\"}";
        await child.Send(state.PadRight(PiConnection.MaxCommandBytes + 1) + "\n" +
            state.PadRight(PiConnection.MaxCommandBytes) + "extra" + state + "\n" +
            state.PadRight(PiConnection.MaxCommandBytes) + "\r\n" + state + "\n");
        for (int i = 0; i < 6; i++)
        {
            var response = await child.Until("response");
            Assert.Equal(i >= 4, response.GetProperty("success").GetBoolean());
            Assert.Equal(i >= 4 ? "get_state" : "parse", response.GetProperty("command").GetString());
        }

        const string text = "😀\u2028a\u2029b";
        await child.Send("{\"type\":\"prompt\",\"message\":\"");
        var bytes = Encoding.UTF8.GetBytes(text + "\"}\r\n");
        await child.Input.WriteAsync(bytes.AsMemory(0, 2), TestContext.Current.CancellationToken);
        await child.Input.WriteAsync(bytes.AsMemory(2), TestContext.Current.CancellationToken);
        Assert.True((await child.Until("response")).GetProperty("success").GetBoolean());
        var end = await child.Until("agent_end");
        Assert.Equal(text, end.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("text").GetString());
        await child.Until("agent_settled");
        await child.Finish();
        Assert.Equal(7, child.Trace.Count(i => Type(i) == "response"));
    }

    [Fact(Timeout = 45000)]
    public async Task ToolSteeringAndFollowUp()
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Tool, AfterFirstDelta: gate), new(Reply.Text), new(Reply.Text)], TestContext.Current.CancellationToken);
        await using var child = new Child(server);
        Assert.Equal("started", (await child.Command("prompt", "p", "city")).GetProperty("disposition").GetString());
        Assert.Single(child.Trace);
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((await child.Command("get_state", "s")).GetProperty("isStreaming").GetBoolean());
        await child.Command("prompt", "busy", "busy", false);
        await child.Command("steer", "a", "first");
        await child.Command("steer", "a", "duplicate", false);
        await child.Command("follow_up", "b", "last");
        Assert.Equal(2, (await child.Command("get_state", "q")).GetProperty("pendingMessageCount").GetInt32());
        gate.Release();
        Assert.False((await child.Until("agent_settled")).GetProperty("aborted").GetBoolean());
        await child.Finish();
        Assert.Equal(3, server.Requests.Length);
        Assert.Equal("first", server.Requests[1].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        Assert.Equal("last", server.Requests[2].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        Assert.Equal("Lima", File.ReadAllText(child.Effects));
        foreach (var type in new[] { "tool_execution_start", "tool_execution_end" })
            Assert.Equal("call_fixture", Assert.Single(child.Trace, i => Type(i) == type).GetProperty("toolCallId").GetString());
        Assert.Equal(2, child.Trace.Count(i => Type(i) == "agent_end"));
        Assert.Single(child.Trace, i => Type(i) == "agent_settled");
        Assert.Equal("agent_settled", Type(child.Trace[^1]));
        Assert.Equal("Hello worldHello world", string.Concat(child.Trace.Where(i => Type(i) == "message_update")
            .Select(i => i.GetProperty("assistantMessageEvent")).Where(i => Type(i) == "text_delta")
            .Select(i => i.GetProperty("delta").GetString())));
    }

    [Theory(Timeout = 45000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearArrivalThenStopPreservesPending(bool eof)
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, AfterFirstDelta: gate)], TestContext.Current.CancellationToken);
        await using var child = new Child(server);
        var id = (await child.Command("get_state", "s")).GetProperty("sessionId").GetGuid();
        await child.Command("prompt", "p", "start");
        await gate.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var update = await child.Until("message_update");
        Assert.Equal("text_start", Type(update.GetProperty("assistantMessageEvent")));
        var delta = (await child.Until("message_update")).GetProperty("assistantMessageEvent");
        Assert.Equal("Hello", delta.GetProperty("delta").GetString());
        await child.Command("steer", "a", "remove");
        Assert.Equal("remove", (await child.Command("clear_queue", "c")).GetProperty("steering")[0].GetString());
        await child.Command("follow_up", "b", "retain");
        if (!eof)
        {
            await child.Command("abort", "stop");
            var state = await child.Command("get_state", "idle");
            Assert.False(state.GetProperty("isStreaming").GetBoolean());
            Assert.Equal(1, state.GetProperty("pendingMessageCount").GetInt32());
            await child.Command("prompt", "again", "bypass", false);
        }
        await child.Finish();
        await gate.Canceled.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Single(server.Requests);
        Assert.True(Assert.Single(child.Trace, i => Type(i) == "agent_settled").GetProperty("aborted").GetBoolean());
        Assert.Single(child.Trace, i => Type(i) == "agent_end");
        var snapshot = await (await SqliteAgentStore.OpenAsync(child.DirectoryPath, TestContext.Current.CancellationToken)).ReadAsync(id, TestContext.Current.CancellationToken);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal("retain", Assert.Single(snapshot.PendingInputs).Text);
    }

    [Fact(Timeout = 45000)]
    public async Task BrokenWriterCancelsLiveSession()
    {
        var gate = new ResponseGate();
        await using var server = await ChatServer.StartAsync([new(Reply.Text, gate)], TestContext.Current.CancellationToken);
        await using var child = new Child(server);
        var id = (await child.Command("get_state", "s")).GetProperty("sessionId").GetGuid();
        await child.Command("prompt", "p", "start");
        await gate.Entered.WaitAsync(Token);
        child.Output.Close();
        await child.Send("{\"type\":\"get_state\"}\n");
        await child.Exit(1);
        await gate.Canceled.WaitAsync(Token);
        var snapshot = await (await SqliteAgentStore.OpenAsync(child.DirectoryPath, Token)).ReadAsync(id, Token);
        Assert.Null(snapshot.Thread.ActiveRunId);
        Assert.Equal(RunStatus.Cancelled, Assert.Single(snapshot.Runs).Status);
    }

    [Fact(Timeout = 45000)]
    public async Task ProviderFaultAfterAcceptance()
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Malformed)], TestContext.Current.CancellationToken);
        await using var child = new Child(server);
        await child.Command("prompt", "p", "start");
        await child.Until("agent_settled");
        await child.Finish();
        Assert.Single(child.Trace, i => Type(i) == "response");
        Assert.Equal("error", child.Trace[^4].GetProperty("message").GetProperty("stopReason").GetString());
    }

    [Theory(Timeout = 45000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeadlinePreservesExecutingLeaseEvenDuringAbort(bool abort, bool overflow)
    {
        await using var server = await ChatServer.StartAsync([new(Reply.Tool)], TestContext.Current.CancellationToken);
        await using var child = new Child(server, true);
        var id = (await child.Command("get_state", "s")).GetProperty("sessionId").GetGuid();
        await child.Command("prompt", "p", "start");
        await child.Until("tool_execution_start");
        while (!File.Exists(child.Effects))
            await Task.Delay(20, TestContext.Current.CancellationToken);
        await child.Command("follow_up", "q", "pending");
        if (abort)
            await child.Send("{\"type\":\"abort\",\"id\":\"stop\"}\n");
        if (overflow)
        {
            await child.Send(string.Concat(Enumerable.Repeat("{\"type\":\"get_state\"}\n", 40)));
            await child.Exit(2);
        }
        await child.Finish(2);
        Assert.DoesNotContain(child.Trace, i => Type(i) is "agent_end" or "agent_settled");
        Assert.Equal(3, child.Trace.Count(i => Type(i) == "response"));
        var store = await SqliteAgentStore.OpenAsync(child.DirectoryPath, TestContext.Current.CancellationToken);
        var before = await store.ReadAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal(InvocationStatus.Executing, Assert.Single(before.Invocations).Status);
        await store.RecoverInterruptedRunAsync(id, before.Thread.ActiveRunId!.Value, before.Thread.Revision, TestContext.Current.CancellationToken);
        var after = await store.ReadAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatus.Interrupted, Assert.Single(after.Runs).Status);
        Assert.Equal(InvocationStatus.Uncertain, Assert.Single(after.Invocations).Status);
        Assert.Equal("pending", Assert.Single(after.PendingInputs).Text);
        Assert.Equal("Lima", File.ReadAllText(child.Effects));
    }

    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedOrBrokenOutputStopsWithInputOpen(bool broken)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await using var child = new Child();
        await child.Command("get_state", "ready");
        if (broken)
            child.Output.Close();
        await child.Send("{\"type\":\"prompt\",\"message\":\"" + new string('a', 60000) + "\"}\n");
        await child.Exit(broken ? 1 : 2);
    }
}
