using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static PhaseA;

// Only this supervisor has the provider credential. Both actual terminal
// processes receive a fresh local capability and a closed set of inputs.
internal sealed class PhaseB(string terminal, PhaseWire wire)
{
    internal static string First(string reference) =>
        $"In one short English sentence summarize shipment {reference} containing 17 red and 26 blue crates. Include its exact reference and the total number of crates in digits.";
    internal const string Second = "Eight crates were unloaded. In one short sentence give the earlier shipment's exact reference and the number of crates remaining, in digits.";
    internal static bool Answer(string answer, string reference, bool ws) =>
        answer.Contains(reference, StringComparison.Ordinal) &&
        answer.Contains("crate", StringComparison.OrdinalIgnoreCase) &&
        System.Text.RegularExpressions.Regex.IsMatch(answer.Replace(reference, ""), ws ? @"\b35\b" : @"\b43\b");

    private readonly string local = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Guid thread;
    private int admitted;
    private string stage = "setup";

    internal static async Task<int> Start(string path, bool offline)
    {
        try
        {
            var terminal = Path.GetFullPath(path);
            Check(Path.GetFileName(terminal) == "Terminal.dll");
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(terminal)));
            Console.WriteLine($"Phase B driver={Build} terminal={hash} offline={offline}");
            if (offline) await PhaseFixture.Pi(terminal, hash);
            else
            {
                using var ledger = PhaseLedger.Open(OllamaModel, hash);
                using var wire = new PhaseWire(new(), ledger);
                await new PhaseB(terminal, wire).Run();
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("Phase B stopped. Do not retry.");
            return 1;
        }
    }

    internal async Task Run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxRequestBodySize = OllamaPhase.MaxBytes;
        });
        await using var app = builder.Build();
        using var sender = new HttpMessageInvoker(wire, false);
        app.Run(async context =>
        {
            var request = context.Request;
            if (request.Method != "POST" || request.Path != "/v1/chat/completions" || request.QueryString.HasValue ||
                request.Headers["X-Phase-B"] != local || Interlocked.Exchange(ref admitted, 0) != 1)
            {
                context.Response.StatusCode = 403;
                return;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, context.RequestAborted);
            try
            {
                using var input = new HttpRequestMessage(HttpMethod.Post, "https://ollama.com:443/v1/chat/completions")
                {
                    Content = new StreamContent(request.Body)
                };
                using var response = await sender.SendAsync(input, linked.Token);
                context.Response.ContentType = "text/event-stream";
                await response.Content.CopyToAsync(context.Response.Body, linked.Token);
            }
            catch { context.Abort(); }
        });
        try
        {
            await app.StartAsync(token);
            var endpoint = new Uri(new Uri(app.Urls.Single()), "/v1");
            await Turn(false, endpoint, token);
            await Turn(true, endpoint, token);
            Check(wire.Number == 2);
            Console.WriteLine("Phase B verified");
        }
        catch
        {
            Console.Error.WriteLine($"Stopped check={stage} transport={wire.Stage} request={wire.Number}");
            throw;
        }
        finally
        {
            deadline.Cancel();
            await wire.Close();
        }
    }

    private async Task Turn(bool ws, Uri endpoint, CancellationToken token)
    {
        var mode = ws ? "WebSocket" : "stdio";
        string prompt = ws ? Second : First(wire.Phase.Reference);
        var dotnet = Environment.ProcessPath!;
        var start = new ProcessStartInfo(dotnet)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { terminal, "--phase-b", "--trace" }
        };
        start.Environment.Clear();
        start.Environment["PATH"] = Path.GetDirectoryName(dotnet);
        start.Environment["HOME"] = Path.GetDirectoryName(terminal);
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["PHASE_B_ENDPOINT"] = endpoint.AbsoluteUri;
        start.Environment["PHASE_B_LOCAL"] = local;
        if (ws)
            foreach (string arg in new[] { "--ws", "--open", thread.ToString() }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        using var cleanup = token.Register(() => { try { child.Kill(true); } catch (InvalidOperationException) { } });
        var rendered = child.StandardOutput.ReadToEndAsync(token);
        int records = 0, deltas = 0;
        var text = new StringBuilder();
        try
        {
            async Task<JsonElement> Next(string expected)
            {
                stage = expected;
                string line = await child.StandardError.ReadLineAsync(token) ?? throw new EndOfStreamException();
                if (!ws && records == 0 && line.StartsWith("Session ", StringComparison.Ordinal))
                {
                    thread = Guid.Parse(line[8..]);
                    line = await child.StandardError.ReadLineAsync(token) ?? throw new EndOfStreamException();
                }
                var item = PhaseWire.Parse(Encoding.UTF8.GetBytes(line));
                Check(++records <= 4096 && item.GetProperty("type").ValueEquals(expected));
                return item;
            }
            async Task<JsonElement> Reply(string id, string command)
            {
                var item = await Next("response");
                Check(item.GetProperty("id").ValueEquals(id) && item.GetProperty("command").ValueEquals(command) &&
                    item.GetProperty("success").GetBoolean());
                return item.GetProperty("data");
            }
            var state = await Reply("1", "get_state");
            Check(state.GetProperty("sessionId").GetGuid() == thread && !state.GetProperty("isStreaming").GetBoolean() &&
                state.GetProperty("pendingMessageCount").GetInt32() == 0 && state.GetProperty("messageCount").GetInt32() == (ws ? 2 : 0));
            Interlocked.Exchange(ref admitted, 1);
            await child.StandardInput.WriteLineAsync(prompt);
            Check((await Reply("2", "prompt")).GetProperty("disposition").ValueEquals("started"));
            await Next("agent_start");
            await Next("turn_start");
            foreach (var kind in new[] { "message_start", "message_end" })
                Message((await Next(kind)).GetProperty("message"), "user", prompt);
            Check((await Next("message_start")).GetProperty("message").GetProperty("role").ValueEquals("assistant"));
            var first = (await Next("message_update")).GetProperty("assistantMessageEvent");
            Check(first.GetProperty("type").ValueEquals("text_start") && first.GetProperty("contentIndex").GetInt32() == 0);
            while (true)
            {
                var update = (await Next("message_update")).GetProperty("assistantMessageEvent");
                var type = update.GetProperty("type").GetString();
                Check(update.GetProperty("contentIndex").GetInt32() == 0);
                if (type == "text_end")
                {
                    Check(deltas >= 2 && update.GetProperty("content").ValueEquals(text.ToString()));
                    break;
                }
                Check(type == "text_delta");
                text.Append(update.GetProperty("delta").GetString());
                Check(text.Length <= 8192);
                deltas++;
                wire.Phase.FirstDelta.TrySetResult();
            }
            var answer = text.ToString();
            await wire.Settled.WaitAsync(token);
            stage = "answer";
            Check(wire.PiText.ToString() == answer && Answer(answer, wire.Phase.Reference, ws));
            var assistant = (await Next("message_end")).GetProperty("message");
            Message(assistant, "assistant", answer);
            var usage = assistant.GetProperty("usage");
            Check(assistant.GetProperty("model").ValueEquals(OllamaModel) && assistant.GetProperty("stopReason").ValueEquals("stop") &&
                usage.GetProperty("input").GetInt32() == wire.Input && usage.GetProperty("output").GetInt32() == wire.Output &&
                usage.GetProperty("totalTokens").GetInt32() == wire.Input + wire.Output);
            var turn = await Next("turn_end");
            Check(JsonElement.DeepEquals(assistant, turn.GetProperty("message")) && turn.GetProperty("toolResults").GetArrayLength() == 0);
            var end = await Next("agent_end");
            Message(end.GetProperty("messages")[0], "user", prompt);
            Check(!end.GetProperty("willRetry").GetBoolean() && end.GetProperty("messages").GetArrayLength() == 2 &&
                JsonElement.DeepEquals(assistant, end.GetProperty("messages")[1]));
            Check(!(await Next("agent_settled")).GetProperty("aborted").GetBoolean());
            await child.StandardInput.WriteLineAsync("/history");
            var history = (await Reply("3", "get_messages")).GetProperty("messages");
            Check(history.GetArrayLength() == (ws ? 4 : 2));
            if (ws)
            {
                Message(history[0], "user", First(wire.Phase.Reference));
                Message(history[1], "assistant", wire.PreviousText!);
            }
            Message(history[ws ? 2 : 0], "user", prompt);
            Message(history[ws ? 3 : 1], "assistant", answer);
            await child.StandardInput.WriteLineAsync("/quit");
            await child.WaitForExitAsync(token);
            stage = "terminal-exit";
            Check(child.ExitCode == 0 && await child.StandardError.ReadLineAsync(token) == null);
            var output = await rendered;
            Check(output.Contains($"{mode}   |   Phase B") && output.Contains("Assistant   " + answer) &&
                output.Contains("SQLite   Completed") && output.Contains("End history") &&
                (!ws || output.Contains("reopened 1 runs, last Completed")));
            stage = "sqlite";
            var store = await SqliteAgentStore.OpenAsync(Path.Combine(Path.GetDirectoryName(terminal)!, "state"), token);
            var saved = await store.ReadAsync(thread, token);
            Check(saved.Thread.ActiveRunId == null && saved.PendingInputs.IsEmpty && saved.Messages.Length == history.GetArrayLength() &&
                saved.Runs.Length == (ws ? 2 : 1) && saved.Runs.All(r => r.Status == RunStatus.Completed && r.ModelCalls == 1 && r.ToolCalls == 0) &&
                saved.Messages[^1].Content.Single() is TextBlock block && block.Text == answer);
            wire.PreviousText = answer;
            Console.WriteLine($"{mode} records={records} deltas={deltas} crates={(ws ? 35 : 43)} stored={saved.Messages.Length} settled=true");
            await wire.Reconcile(token);
        }
        finally { if (!child.HasExited) child.Kill(true); }
    }

    private static void Message(JsonElement message, string role, string expected)
    {
        var block = message.GetProperty("content").EnumerateArray().Single();
        Check(message.GetProperty("role").ValueEquals(role) && block.GetProperty("type").ValueEquals("text") &&
            block.GetProperty("text").ValueEquals(expected));
    }
}
