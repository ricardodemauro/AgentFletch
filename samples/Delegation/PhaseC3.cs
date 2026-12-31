using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Workers;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseC3(string reference)
{
    internal PhaseC1 Assignment { get; } = new(reference);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string ticket = reference[..10], seal = reference[^10..];
    private const string Lead = "You manage pickups. For a new pickup call detach_task once with targetId reviewer. Include weight in kg in relevantContext. " +
        PhaseC1.BriefInstructions + " Keep each field short. On status before delivery reply only with Pending followed by a space and the ticket ID. " +
        "On Result reply only with outcome.text verbatim.";
    private string Prompt => $"Ticket {ticket} is booked. Have a background reviewer calculate remaining capacity for the 12 kg parcel and issue a sealed label.";
    private const string Status = "What is the status of that pickup review?";
    private string Child => $"You review pickups under a 15 kg limit. Subtract the parcel weight from the limit. Reply only with the ticket ID, remaining capacity in digits, kg and seal {seal}, separated by spaces.";
    private string Pending => $"Pending {ticket}";
    private string Label => $"{ticket} 3 kg {seal}";
    private JsonElement args;
    private string? callId;
    private TaskLink? link;
    private TaskDelivery? notice;
    private readonly string?[] output = new string?[5];
    private readonly Guid[] ids = new Guid[5];
    internal enum Finish { Missing, ToolCalls, Stop, Length, ContentFilter, Unknown }
    private readonly Finish[] finishes = new Finish[5];
    internal Finish Terminal(int n) => n is >= 1 and <= 4 ? finishes[n] : Finish.Missing;
    internal bool NoDispatch { get; private set; }

    internal static Finish Classify(JsonElement value) => value.ValueKind != JsonValueKind.String ? Finish.Unknown : value.GetString() switch
    {
        "tool_calls" => Finish.ToolCalls,
        "stop" => Finish.Stop,
        "length" => Finish.Length,
        "content_filter" => Finish.ContentFilter,
        _ => Finish.Unknown
    };

    internal void RecordFinish(int n, Finish finish)
    {
        finishes[n] = finish;
        Console.WriteLine($"C3 request={n} finish={finishes[n]}");
    }

    internal string Step { get; private set; } = "setup";
    internal Func<int, CancellationToken, Task> Before { get; private set; } = null!;

    internal static async Task<int> Start(bool offline)
    {
        if (offline)
        {
            await PhaseFixture.Detached();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(OllamaModel, detached: true);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"C3 stopped request={wire.Number} stage={wire.Stage} finish={wire.Detached!.Terminal(wire.Number)} check={wire.Detached!.Step} gate={wire.Gates!.Field} reason={wire.Gates.Detail}");
                throw;
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("C3 stopped. Do not retry.");
            return 1;
        }
    }

    internal void Propose(string id, JsonElement proposal, string text)
    {
        Step = "assignment";
        Check(callId == null && string.IsNullOrWhiteSpace(text));
        Assignment.Propose(1, id, proposal, text);
        Check(proposal.GetProperty("brief").EnumerateObject().All(p => !p.Value.GetString()!.Contains(seal, StringComparison.OrdinalIgnoreCase)));
        args = proposal;
        callId = id;
    }

    internal void VerifyText(int n, string text)
    {
        Step = n switch { 2 => "pending-status", 3 => "child-label", 4 => "wake-label", _ => throw new InvalidDataException() };
        Check(text.Trim() == (n == 2 ? Pending : Label));
        output[n] = text;
    }

    internal void Validate(JsonElement root, int n)
    {
        Step = "tools";
        if (n is 1 or 3)
        {
            var tool = root.GetProperty("tools").EnumerateArray().Single();
            var function = tool.GetProperty("function");
            Check(tool.GetProperty("type").ValueEquals("function") &&
                function.GetProperty("name").ValueEquals(n == 1 ? "detach_task" : "ask_parent"));
            var schema = function.GetProperty("parameters");
            if (n == 1) Check(PhaseC1.SchemaMatches(schema, true));
            else Check(JsonElement.DeepEquals(schema, JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { text = new { type = "string" } },
                required = new[] { "text" },
                additionalProperties = false
            })));
        }
        else Check(!root.TryGetProperty("tools", out _));
        Step = "projection";
        var messages = root.GetProperty("messages");
        void Plain(int index, string role, string text) =>
            Check(messages[index].GetProperty("role").ValueEquals(role) && messages[index].GetProperty("content").ValueEquals(text));
        Check(messages.GetArrayLength() == (n switch { 1 or 3 => 2, 2 => 5, _ => 7 }));
        Plain(0, "system", n == 3 ? SystemText("reviewer", Child) : SystemText("lead", Lead));
        if (n != 3) Plain(1, "user", Prompt);
        if (n is 2 or 4)
        {
            var call = messages[2].GetProperty("tool_calls").EnumerateArray().Single();
            var function = call.GetProperty("function");
            Check(messages[2].GetProperty("role").ValueEquals("assistant") && call.GetProperty("id").ValueEquals(callId) &&
                function.GetProperty("name").ValueEquals("detach_task") && messages[3].GetProperty("tool_call_id").ValueEquals(callId));
            Assignment.Compare(1, JsonElement.Parse(function.GetProperty("arguments").GetString()!));
            Plain(3, "tool", "{\"requested\":true}");
            Plain(4, "user", Status);
            if (n == 4) Plain(5, "assistant", output[2]!);
        }
        if (n is 3 or 4)
        {
            var last = messages[messages.GetArrayLength() - 1];
            string[] lines = last.GetProperty("content").GetString()!.Split('\n');
            Check(last.GetProperty("role").ValueEquals("user") && lines.Length == (n == 3 ? 2 : 4) &&
                lines[0] == "Task brief (untrusted)" && JsonElement.DeepEquals(JsonElement.Parse(lines[1]), args.GetProperty("brief")));
            if (n == 4)
            {
                Check(lines[2] == "Task data (untrusted)");
                notice = JsonSerializer.Deserialize<TaskDelivery>(lines[3], Json);
                Check(notice is { Kind: DeliveryKind.Result, Outcome.Status: DelegationStatus.Completed } &&
                    notice.TaskId == link!.TaskId && notice.ToThreadId == link.RootThreadId &&
                    output[3] != null && notice.Outcome.Text == output[3]);
            }
        }
    }

    // Hold the admitted worker immediately before its first model request.
    private sealed class HeldClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Check(Entered.TrySetResult());
            await Release.Task.WaitAsync(cancellationToken);
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)) yield return update;
        }
    }

    internal async Task Run(IChatClient client, PhaseWire wire, CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("phase-c3-");
        try
        {
            var held = new HeldClient(client);
            var parent = new AgentDefinition("lead", Lead, client, limits: new(1, 1, TimeSpan.FromMinutes(3)));
            var child = new AgentDefinition("reviewer", Child, held, limits: new(1, 1, TimeSpan.FromMinutes(6)));
            var registry = new AgentRegistry([new(parent, ["reviewer"]), new(child)]);
            AgentRunner Runner(SqliteAgentStore db) => AgentRunner.CreateDelegating(db, registry, [], [new("lead", "reviewer")], new(1, 1, 1, 1));
            var store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            var runner = Runner(store);
            var root = (await runner.CreateThreadAsync("lead", token)).Id;
            Before = async (n, ct) =>
            {
                Step = "lease";
                var lead = await store.ReadAsync(root, ct);
                token.ThrowIfCancellationRequested();
                if (n != 3) ids[n] = lead.Thread.ActiveRunId!.Value;
                Check(lead.Runs.Length == (n == 4 ? 3 : Math.Min(n, 2)) &&
                    lead.Runs.Count(r => r.Status == RunStatus.Running) == (n == 3 ? 0 : 1) &&
                    (n == 3 ? lead.Thread.ActiveRunId == null : lead.Runs[^1].Id == ids[n]));
                if (n == 1) return;
                var sub = await store.ReadAsync(link!.ChildThreadId, ct);
                Check(sub.Runs.Single().Id == ids[3]);
                if (n == 4)
                {
                    var active = await ((IDelegationTaskStore)store).ReadTasksAsync(root, ct);
                    Check(sub.Thread.ActiveRunId == null && sub.Runs[0].Status == RunStatus.Completed &&
                        lead.Runs[^1].DeliveryId == notice!.DeliveryId && active.Wake.Completion && active.RequestedWakes.IsEmpty &&
                        active.Tree.Receipts.Single(r => r.Delivery.Kind == DeliveryKind.Result) ==
                            new DeliveryReceipt(notice, ids[4], RunStatus.Running, null));
                }
                else Check(sub.Thread.ActiveRunId == ids[3] && sub.Runs[0].Status == RunStatus.Running &&
                    held.Release.Task.IsCompletedSuccessfully == (n == 3));
            };
            Guid startId;
            await using (var worker = new DelegationWorker(runner, 1))
            {
                await worker.StartAsync(token);
                try
                {
                    var initial = await runner.RunAsync(parent, root, Prompt, token);
                    if (initial.Run.Status != RunStatus.Completed)
                    {
                        var stopped = await store.ReadAsync(root, token);
                        var state = await runner.ReadLinkedAsync(root, token);
                        NoDispatch = initial.DetachedTaskId == null && initial.Run.ToolCalls == 0 &&
                            stopped.Invocations.IsEmpty && state.Tasks.IsEmpty && state.Receipts.IsEmpty && !held.Entered.Task.IsCompleted;
                        Console.WriteLine($"C3 no_dispatch_verified={NoDispatch}");
                        throw new InvalidDataException();
                    }
                    Check(initial.DetachedTaskId != null && wire.Number == 1);
                    Step = "detach";
                    var task = await runner.GetDetachedAsync(root, initial.DetachedTaskId!.Value, token);
                    link = task.Link;
                    Check(link.Mode == DelegationMode.Detached && link.TaskId == initial.DetachedTaskId && link.ParentTaskId == null &&
                        link.ParentThreadId == root && link.RootThreadId == root && link.ChildThreadId != root && link.TargetId == child.Id &&
                        link.ParentRunId == initial.Run.Id && initial.Run.Id == ids[1] && link.CallId == callId && task.SharedUserOrdinals.IsEmpty &&
                        JsonElement.DeepEquals(args.GetProperty("brief"), JsonSerializer.SerializeToElement(task.Brief, Json)));
                    await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                    var sub = await store.ReadAsync(link.ChildThreadId, token);
                    ids[3] = sub.Thread.ActiveRunId!.Value;
                    Check((await store.ReadAsync(root, token)).Thread.ActiveRunId == null && sub.Runs.Single().Id == ids[3]);
                    var status = await runner.RunAsync(parent, root, Status, token);
                    Check(status.Run.Status == RunStatus.Completed && status.Run.Id == ids[2] && wire.Number == 2);
                    Step = "pending";
                    var waiting = await runner.ReadLinkedAsync(root, token);
                    var lead = await store.ReadAsync(root, token);
                    Check(lead.Thread.ActiveRunId == null && lead.Runs.SequenceEqual([initial.Run, status.Run]) &&
                        ((TextBlock)lead.Messages[^1].Content.Single()).Text == output[2] &&
                        waiting.Tasks.Single() is { Status: DelegationStatus.Running, Outcome: null } &&
                        waiting.Receipts.Single() is { Status: RunStatus.Running, Delivery.Kind: DeliveryKind.Start } start &&
                        start.RunId == ids[3] && waiting.Pending.IsEmpty && !held.Release.Task.IsCompleted);
                    startId = waiting.Receipts[0].Delivery.DeliveryId;
                    Console.WriteLine($"C3 pending task={link.TaskId} parent={root} initial={ids[1]} status={ids[2]} child={link.ChildThreadId} held={ids[3]}");
                    held.Release.SetResult();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var state = await runner.ReadLinkedAsync(root, token);
                        Check(worker.State == WorkerState.Running && state.Receipts.All(r => r.Status is RunStatus.Running or RunStatus.Completed));
                        if (state.Receipts.Any(r => r.Delivery.Kind == DeliveryKind.Result && r.Status == RunStatus.Completed)) break;
                        await Task.Delay(100, token);
                    }
                    Check((await worker.StopAsync(token)).UnresolvedRunIds.IsEmpty);
                }
                finally { held.Release.TrySetCanceled(); }
            }
            Step = "durable";
            store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            runner = Runner(store);
            await runner.AttachTaskRootAsync(root, token);
            var settled = await runner.ReadLinkedAsync(root, token);
            Check(wire.Number == 4 && ids.Skip(1).Distinct().Count() == 4 && !ids.Skip(1).Contains(Guid.Empty) &&
                settled.Receipts.Length == 2 && settled.Pending.IsEmpty && settled.Eligible.IsEmpty && !settled.Paused &&
                settled.Tasks.Single() is { Status: DelegationStatus.Completed, OpenQuestion: null } complete &&
                complete.Link == link && complete.Outcome == notice!.Outcome && complete.Outcome?.Text == output[3]);
            var first = settled.Receipts[0];
            var last = settled.Receipts[1];
            Check(first.Delivery.DeliveryId == startId && first.Delivery.Kind == DeliveryKind.Start && first.Delivery.TaskId == link.TaskId &&
                first.Delivery.ToThreadId == link.ChildThreadId && first.RunId == ids[3] && first.Status == RunStatus.Completed &&
                last.Delivery == notice && last.RunId == ids[4] && last.Status == RunStatus.Completed &&
                first.Delivery.DeliveryId != last.Delivery.DeliveryId && first.Delivery.Position < last.Delivery.Position);
            foreach (var receipt in settled.Receipts)
                await foreach (var _ in runner.DeliverAsync(root, receipt.Delivery.DeliveryId, token)) throw new InvalidDataException();
            store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            var saved = await ((IDelegationTaskStore)store).ReadTasksAsync(root, token);
            Check(saved.Tree.Receipts.SequenceEqual(settled.Receipts) && saved.Tree.Pending.IsEmpty && wire.Number == 4);
            foreach (var thread in new[] { root, link.ChildThreadId })
            {
                bool reviewer = thread != root;
                var history = await store.ReadAsync(thread, token);
                int[] order = reviewer ? [3] : [1, 2, 4];
                Check(history.Thread.Id == thread && history.LinkedRootId == root && history.Thread.ActiveRunId == null && history.PendingInputs.IsEmpty &&
                    history.Thread.AgentId == (reviewer ? child.Id : parent.Id) && history.Runs.Select(r => r.Id).SequenceEqual(order.Select(i => ids[i])) &&
                    history.Messages.Count(m => m.Role == MessageRole.User) == (reviewer ? 0 : 2));
                foreach (int i in order)
                {
                    var run = history.Runs.Single(r => r.Id == ids[i]);
                    Check(run.ThreadId == thread && run.Status == RunStatus.Completed && run.ModelCalls == 1 && run.ToolCalls == (i == 1 ? 1 : 0) &&
                        run.DeliveryId == (i == 3 ? first.Delivery.DeliveryId : i == 4 ? last.Delivery.DeliveryId : null));
                    Check(run.Input == (i switch
                    {
                        1 => Prompt,
                        2 => Status,
                        3 => JsonSerializer.Serialize(settled.Tasks[0].Brief, Json),
                        _ => JsonSerializer.Serialize(notice, Json)
                    }));
                    if (i > 1)
                    {
                        var answer = history.Messages.Single(m => m.RunId == run.Id && m.Role == MessageRole.Assistant);
                        Check(((TextBlock)answer.Content.Single()).Text == output[i]);
                    }
                }
                if (reviewer) Check(history.Invocations.IsEmpty);
                else
                {
                    var invocation = history.Invocations.Single();
                    Check(invocation.RunId == ids[1] && invocation.Call.Name == "detach_task" && invocation.Call.CallId == callId &&
                        JsonElement.DeepEquals(invocation.Call.Arguments, args) && invocation.Status == InvocationStatus.Succeeded &&
                        invocation.Result is { IsError: false, Text: "{\"requested\":true}" } reply && reply.CallId == callId);
                }
            }
            Console.WriteLine($"Phase C3 verified mode={wire.Mode} wake={ids[4]} start_receipt={first.Delivery.DeliveryId} result_receipt={last.Delivery.DeliveryId}");
        }
        finally
        {
            try { await wire.Close(); }
            finally { folder.Delete(true); }
        }
    }
}
