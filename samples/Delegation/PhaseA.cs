using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

internal sealed class PhaseA : ITool<PhaseA.Entry, string>
{
    internal static string SystemText(string id, string text = "") => new AgentIdentity(id, id).Compose(text);

    internal const string Model = "google/gemma-4-31b-it:free";
    internal const string PaidModel = "openai/gpt-oss-120b";
    internal const string OllamaModel = "gpt-oss:120b";
    internal const string Tool = "directory_lookup";
    internal static readonly string Build = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(PhaseA).Assembly.Location)));
    internal readonly string Reference = Guid.NewGuid().ToString("N");
    internal readonly TaskCompletionSource FirstDelta = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string? CallId;
    internal string? Code;
    internal int Calls;
    private Guid thread;
    private Guid run;
    private bool agreed;

    internal static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException();
    }

    internal static async Task<int> Start(string[] args)
    {
        if (args is ["--phase-a-test"])
        {
            await PhaseFixture.Verify();
            return 0;
        }
        if (args is not ["--live", "openrouter-free", "--model", Model, "--phase", "A"] and
            not ["--live", "ollama", "--model", OllamaModel, "--phase", "A"] and
            not ["--live", "openrouter-capped", "--model", PaidModel, "--phase", "A"])
            return 2;
        try
        {
            using var approval = PhaseLedger.Open(args[3]);
            using var wire = new PhaseWire(new(), approval);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"Stopped stage={wire.Stage} request={wire.Number} verified-native={wire.Phase.Calls}");
                return 1;
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("Phase A stopped. Check approval, route and last verified step. Do not retry.");
            return 1;
        }
    }

    public sealed record Entry(int Id);
    public string Name => Tool;
    public string Description => "Read the current reference code for synthetic directory entry 7 by integer id.";

    public ValueTask<string> ExecuteAsync(Entry input, ToolContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(agreed && input.Id == 7 && context == new ToolContext(thread, run, CallId!) && ++Calls == 1);
        Code = Guid.NewGuid().ToString("N");
        return ValueTask.FromResult(Code);
    }

    internal static void Argument(JsonElement value) =>
        Check(value.EnumerateObject().Single().Name == "id" && value.GetProperty("id").GetInt32() == 7);

    // The runner executes only after clean enumeration. Compare the adapter's complete
    // proposal to the independently validated raw call before exposing it.
    private sealed class CheckedClient(IChatClient inner, PhaseWire wire) : DelegatingChatClient(inner)
    {
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var phase = wire.Phase;
            int calls = 0, receipts = 0;
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                if (wire.IsOllama)
                    foreach (var receipt in update.Contents.OfType<UsageContent>())
                    {
                        var usage = receipt.Details;
                        Check(++receipts == 1 && usage.InputTokenCount == wire.Input &&
                            usage.OutputTokenCount == wire.Output && usage.TotalTokenCount == wire.Input + wire.Output);
                    }
                foreach (var call in update.Contents.OfType<FunctionCallContent>())
                {
                    wire.Stage = "adapter-call";
                    Check(++calls == 1 && wire.Lookup && call.Name == wire.ExpectedTool && call.CallId == phase.CallId &&
                        call.Exception == null && call.Arguments != null && !call.InformationalOnly);
                    var args = JsonSerializer.SerializeToElement(call.Arguments);
                    if (wire.Files != null) wire.Files.Compare(wire.Number, args);
                    else if (wire.Detached != null) wire.Detached.Assignment.Compare(wire.Number, args);
                    else if (wire.Linked != null) wire.Linked.Compare(wire.Number, args);
                    else if (wire.Transfer == null) Argument(args);
                    else wire.Transfer.Compare(wire.Number, args);
                }
                yield return update;
            }
            await wire.Settled.WaitAsync(cancellationToken);
            Check(!wire.IsOllama || receipts == 1);
            Check(calls == (wire.Lookup ? 1 : 0));
            // The proposal is provisional until enumeration finishes. Keep native
            // dispatch blocked until accounting has caught up for this POST.
            if (wire.IsOllama && wire.Lookup)
            {
                Console.WriteLine("Typed proposal validated, accounting pending");
                await wire.Reconcile(cancellationToken);
                wire.Files?.Authorize(wire.Number);
            }
            if (wire.Detached != null && !wire.Lookup)
            {
                wire.Detached.VerifyText(wire.Number, wire.PiText.ToString());
                await wire.Reconcile(cancellationToken);
            }
            phase.agreed = calls == 1;
            wire.Stage = "runner";
        }
    }

    internal async Task Run(PhaseWire wire, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(wire.Files != null ? 17 : wire.Linked != null || wire.Detached != null ? 14 : wire.IsOllama ? 9 : 3));
        var token = deadline.Token;
        using var http = new HttpClient(wire, false);
        var options = new OpenAIClientOptions
        {
            Endpoint = wire.IsOllama ? new("https://ollama.com/v1") : new("https://openrouter.ai/api/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        using var client = new CheckedClient(new ChatClient(wire.ModelId, new ApiKeyCredential(wire.Credential), options).AsIChatClient(), wire);
        if (wire.Files != null)
        {
            await wire.Files.Run(client, wire, token);
            return;
        }
        if (wire.Detached != null)
        {
            await wire.Detached.Run(client, wire, token);
            return;
        }
        if (wire.Linked != null)
        {
            await wire.Linked.Run(client, wire, token);
            return;
        }
        if (wire.Transfer != null)
        {
            await wire.Transfer.Run(client, wire, token);
            return;
        }
        Console.WriteLine($"Phase A build={Build} model={wire.ModelId} mode={wire.Mode} endpoint={wire.Endpoint} upstream_replay=unobservable");
        var directory = Directory.CreateTempSubdirectory("phase-a-");
        try
        {
            var store = await SqliteAgentStore.OpenAsync(directory.FullName, token);
            var runner = new AgentRunner(store);
            var chat = new AgentDefinition("chat", "", client, limits: new(1, 0));
            var lookup = new AgentDefinition("directory", "", client, [this], new(2, 1), (context, call) =>
            {
                run = context.RunId;
                Argument(call.Arguments);
                return agreed && call.CallId == CallId && call.Name == Tool;
            });
            var ids = new HashSet<Guid>();
            thread = (await runner.CreateThreadAsync(chat.Id, token)).Id;
            await Turn(chat, $"Describe a fictional shipment in two English sentences including its tracking reference {Reference}.", 1);
            store = await SqliteAgentStore.OpenAsync(directory.FullName, token);
            runner = new AgentRunner(store);
            await Turn(chat, "What was the tracking reference of that shipment?", 2);
            thread = (await runner.CreateThreadAsync(lookup.Id, token)).Id;
            await Turn(lookup, "Read the current reference code for directory entry 7 using the directory lookup tool. Return the code verbatim.", wire.PostLimit);
            Check(wire.Number == wire.PostLimit && Calls == 1);
            Console.WriteLine("Phase A verified");

            async Task Turn(AgentDefinition agent, string prompt, int last)
            {
                var before = await store.ReadAsync(thread, token);
                Check(before.Messages.Length == (last == 2 ? 2 : 0) && before.Thread.ActiveRunId == null);
                List<AgentEvent> events = [];
                long first = 0;
                await foreach (var item in runner.StreamAsync(agent, thread, prompt, token))
                {
                    if (item is TextDelta { Text.Length: > 0 } && first == 0)
                    {
                        first = Stopwatch.GetTimestamp();
                        FirstDelta.TrySetResult();
                    }
                    events.Add(item);
                }
                token.ThrowIfCancellationRequested();
                var start = events.OfType<RunStarted>().Single();
                var end = events.OfType<RunEnded>().Single();
                var result = end.Result;
                var after = await store.ReadAsync(thread, token);
                int tools = last == wire.PostLimit ? 1 : 0;
                Check(events[0] == start && events[^1] == end && ids.Add(start.RunId) &&
                    events.All(e => e.RunId == start.RunId && e is not (RunError or ToolRejected)) &&
                    result.Run.Status == RunStatus.Completed && result.Run.ThreadId == thread &&
                    result.Run.Input == prompt && result.Run.ModelCalls == 1 + tools && result.Run.ToolCalls == tools &&
                    result.Rejections.IsEmpty && wire.Number == last && after.Thread.ActiveRunId == null &&
                    after.Runs.SequenceEqual(before.Runs.Append(result.Run)));
                var added = after.Messages.Skip(before.Messages.Length).ToArray();
                Check(added.Length == 2 + tools * 2 && added.All(m => m.RunId == start.RunId && m.ThreadId == thread) &&
                    added[0].Role == MessageRole.User && added[0].Content.Single() is TextBlock input && input.Text == prompt &&
                    added[^1].Role == MessageRole.Assistant && events.OfType<MessageEnded>().Last().Message.Ordinal == added[^1].Ordinal);
                foreach (var m in before.Messages)
                {
                    var saved = after.Messages.Single(x => x.Ordinal == m.Ordinal);
                    Check(saved.RunId == m.RunId && saved.Role == m.Role && saved.CreatedUtc == m.CreatedUtc &&
                        ((TextBlock)saved.Content.Single()).Text == ((TextBlock)m.Content.Single()).Text);
                }
                string text = ((TextBlock)added[^1].Content.Single()).Text;
                wire.Stage = "model-outcome";
                Check(text.Contains(last == wire.PostLimit ? Code! : Reference, StringComparison.Ordinal));
                if (last != wire.PostLimit)
                    Check(string.Concat(events.OfType<TextDelta>().Select(d => d.Text)) == text);
                if (last == 1)
                {
                    wire.Stage = "stream-timing";
                    Check(first != 0 && first < wire.Finish && wire.Fragments >= 2 &&
                        text.Length > Reference.Length + 15);
                    Console.WriteLine($"Streaming frames={wire.Fragments} delta_ticks={first} finish_ticks={wire.Finish}");
                }
                if (last == wire.PostLimit)
                {
                    wire.Stage = "tool-history";
                    var started = events.OfType<ToolStarted>().Single();
                    var ended = events.OfType<ToolEnded>().Single();
                    var call = (ToolCallBlock)added[1].Content.OfType<ToolCallBlock>().Single();
                    var reply = (ToolResultBlock)added[2].Content.Single();
                    Argument(call.Arguments);
                    Check(events.IndexOf(started) < events.IndexOf(ended) && started.CallId == CallId && await started.Dispatched && ended.CallId == CallId &&
                        started.Name == Tool && !ended.IsError && ended.Result == reply.Text &&
                        call.Name == Tool && call.CallId == CallId && reply.Name == Tool && reply.CallId == CallId &&
                        !reply.IsError && reply.Text == JsonSerializer.Serialize(Code) && Calls == 1 &&
                        after.Invocations.Single().Status == InvocationStatus.Succeeded);
                }
                if (wire.IsOllama)
                {
                    Console.WriteLine($"Response and SQLite verified turn={ids.Count} native={Calls} accounting=pending");
                    await wire.Reconcile(token);
                }
                Console.WriteLine($"Verified turn={ids.Count} posts={last} native={Calls}");
            }
        }
        finally
        {
            deadline.Cancel();
            try { await wire.Close(); }
            finally { directory.Delete(true); }
        }
    }

}
