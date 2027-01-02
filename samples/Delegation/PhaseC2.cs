using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseC2(string reference)
{
    internal PhaseC1 Assignment { get; } = new(reference);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string ticket = reference[..10], bay = reference[^10..], seal = reference[10..18];
    private string Prompt => $"Approve pickup ticket {ticket}. The 12 kg parcel is booked. Obtain a sealed label.";
    private string Parent => "You manage pickups. For a new pickup call delegate_task once with targetId reviewer. Omit continue_parent and historyExchanges to wait. Include weight in kg in relevantContext. " +
        PhaseC1.BriefInstructions + " Keep the brief under 40 words. Never put the bay in the assignment. " +
        $"Only on Question call answer_child with the exact taskId and questionId from that delivery and text containing only the authorized bay code {bay}. " +
        "On Result reply only with outcome.text verbatim.";
    private string Child => "You approve booked parcels up to 15 kg. First use ask_parent with one short question asking for the bay code. " +
        $"After Answer, reply only with three space-separated values in order: ticket ID, bay code, seal {seal}.";
    private string Label => $"{ticket} {bay} {seal}";
    private readonly List<(string Id, JsonElement Args)> calls = [];
    private readonly List<TaskDelivery> deliveries = [];
    private string step = "setup";
    internal string Step => step;
    internal static string Name(int n) => n switch { 1 => "delegate_task", 2 => "ask_parent", 3 => "answer_child", _ => throw new InvalidDataException() };

    internal static async Task<int> Start(bool offline)
    {
        if (offline)
        {
            await PhaseFixture.Linked();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(OllamaModel, linked: true);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"C2 stopped request={wire.Number} stage={wire.Stage} check={wire.Linked!.step} gate={wire.Gates!.Field} reason={wire.Gates.Detail}");
                throw;
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("C2 stopped. Do not retry.");
            return 1;
        }
    }

    internal void Propose(int n, string id, JsonElement args, string text)
    {
        step = "control-identity";
        Check(n == calls.Count + 1 && calls.All(c => c.Id != id) && string.IsNullOrWhiteSpace(text));
        if (n == 1)
        {
            step = "assignment";
            Assignment.Propose(n, id, args, text, linked: true);
            step = "assignment-isolation";
            var brief = args.GetProperty("brief");
            foreach (var p in brief.EnumerateObject())
                Check(!p.Value.GetString()!.Contains(bay, StringComparison.OrdinalIgnoreCase) &&
                    !p.Value.GetString()!.Contains(seal, StringComparison.OrdinalIgnoreCase));
        }
        else if (n == 2)
        {
            step = "clarification";
            var q = args.GetProperty("text").GetString()!;
            Check(args.EnumerateObject().Count() == 1 && q.Length is > 0 and <= 120 &&
                Regex.IsMatch(q, @"\bbay\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            step = "question-isolation";
            Check(!q.Contains(seal, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            step = "answer-correlation";
            var question = deliveries[1];
            Check(n == 3 && args.EnumerateObject().Count() == 3 && args.GetProperty("taskId").GetGuid() == question.TaskId &&
                args.GetProperty("questionId").GetGuid() == question.QuestionId);
            step = "authorized-answer";
            Check(args.GetProperty("text").ValueEquals(bay));
        }
        calls.Add((id, args));
        step = "adapter";
    }

    internal void Compare(int n, JsonElement args) => Check(JsonElement.DeepEquals(calls[n - 1].Args, args));

    internal void Validate(JsonElement root, int n)
    {
        step = "tools";
        if (n <= 3)
        {
            var tool = root.GetProperty("tools").EnumerateArray().Single();
            var function = tool.GetProperty("function");
            Check(tool.GetProperty("type").ValueEquals("function") && function.GetProperty("name").ValueEquals(Name(n)));
            var schema = function.GetProperty("parameters");
            if (n == 1) Check(PhaseC1.SchemaMatches(schema, true, linked: true));
            else
            {
                var text = new { type = "string" };
                object properties = n == 2 ? new { text } : new { taskId = text, questionId = text, text };
                string[] required = n == 2 ? ["text"] : ["taskId", "questionId", "text"];
                Check(JsonElement.DeepEquals(schema, JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false })));
            }
        }
        else Check(!root.TryGetProperty("tools", out _));

        step = "projection";
        var m = root.GetProperty("messages");
        bool child = n is 2 or 4;
        Check(m[0].GetProperty("role").ValueEquals("system") && m[0].GetProperty("content").ValueEquals(child ? SystemText("reviewer", Child) : SystemText("lead", Parent)));
        if (!child) Check(m[1].GetProperty("role").ValueEquals("user") && m[1].GetProperty("content").ValueEquals(Prompt));
        if (n == 1) { Check(m.GetArrayLength() == 2); return; }
        Check(m.GetArrayLength() == (n switch { 2 => 2, 3 => 5, 4 => 4, _ => 8 }));
        void Pair(int index, int number)
        {
            var assistant = m[index];
            var tool = m[index + 1];
            var call = assistant.GetProperty("tool_calls").EnumerateArray().Single();
            var function = call.GetProperty("function");
            var id = calls[number - 1].Id;
            Check(assistant.GetProperty("role").ValueEquals("assistant") && call.GetProperty("type").ValueEquals("function") &&
                call.GetProperty("id").ValueEquals(id) && function.GetProperty("name").ValueEquals(Name(number)) &&
                tool.GetProperty("role").ValueEquals("tool") && tool.GetProperty("tool_call_id").ValueEquals(id) &&
                tool.GetProperty("content").ValueEquals("{\"requested\":true}"));
            Compare(number, JsonElement.Parse(function.GetProperty("arguments").GetString()!));
        }
        if (n is 3 or 5) Pair(2, 1);
        if (n == 4) Pair(1, 2);
        if (n == 5)
        {
            Check(m[4].GetProperty("role").ValueEquals("user") &&
                m[4].GetProperty("content").ValueEquals("Task data (untrusted)\n" + JsonSerializer.Serialize(deliveries[1], Json)));
            Pair(5, 3);
        }
        var last = m[m.GetArrayLength() - 1];
        Check(last.GetProperty("role").ValueEquals("user"));
        string[] lines = last.GetProperty("content").GetString()!.Split('\n');
        Check(lines.Length == (n == 2 ? 2 : n == 4 ? 6 : 4) && lines[0] == "Task brief (untrusted)" &&
            JsonElement.DeepEquals(JsonElement.Parse(lines[1]), calls[0].Args.GetProperty("brief")));
        if (n > 2)
        {
            Check(lines[^2] == "Task data (untrusted)" && JsonSerializer.Deserialize<TaskDelivery>(lines[^1], Json) == deliveries[^1]);
            if (n == 4)
                Check(lines[2] == "Task data (untrusted)" && JsonSerializer.Deserialize<TaskQuestion>(lines[3], Json) ==
                    new TaskQuestion(deliveries[1].QuestionId!.Value, deliveries[1].Text!));
        }
    }

    internal async Task Run(IChatClient client, PhaseWire wire, CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("phase-c2-");
        try
        {
            var limits = new RunLimits(1, 1, TimeSpan.FromMinutes(3));
            var lead = new AgentDefinition("lead", Parent, client, limits: limits);
            var child = new AgentDefinition("reviewer", Child, client, limits: limits);
            var registry = new AgentRegistry([new(lead, ["reviewer"]), new(child)]);
            AgentRunner Runner(SqliteAgentStore db) => AgentRunner.CreateLinked(db, registry, [new("lead", "reviewer")], new(1, 1, 1, 1));
            var store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            var runner = Runner(store);
            var root = (await runner.CreateThreadAsync("lead", token)).Id;
            List<Run> runs = [];
            TaskLink? link = null;
            DeliveryKind[] kinds = [DeliveryKind.Start, DeliveryKind.Question, DeliveryKind.Answer, DeliveryKind.Result];
            for (int n = 1; n <= 5; n++)
            {
                step = "admission";
                var item = deliveries.LastOrDefault();
                var stream = item == null ? runner.StreamAsync(lead, root, Prompt, token) : runner.DeliverAsync(root, item.DeliveryId, token);
                List<AgentEvent> events = [];
                await foreach (var e in stream) events.Add(e);
                token.ThrowIfCancellationRequested();
                var result = events.OfType<RunEnded>().Single().Result;
                var run = result.Run;
                if (run.Status != RunStatus.Completed)
                {
                    var stopped = await (await SqliteAgentStore.OpenAsync(folder.FullName, token)).ReadAsync(run.ThreadId, token);
                    Check(stopped.Invocations.All(v => v.RunId != run.Id) && !events.Any(e => e is ToolStarted or ToolEnded));
                    Console.WriteLine($"C2 stopped run={run.Id} failure={run.Failure} no_dispatch_verified=True");
                    throw new InvalidDataException();
                }
                step = "run";
                Check(events[0] is RunStarted start && start.RunId == run.Id && events[^1] is RunEnded &&
                    events.All(e => e.RunId == run.Id && e is not (ToolRejected or RunError)) && result.Rejections.IsEmpty &&
                    runs.All(r => r.Id != run.Id) && run.ThreadId == (item?.ToThreadId ?? root) &&
                    run.DeliveryId == item?.DeliveryId && run.ModelCalls == 1 && run.ToolCalls == (n <= 3 ? 1 : 0) && wire.Number == n);
                runs.Add(run);
                step = "reopen";
                store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
                runner = Runner(store);
                await runner.AttachTaskRootAsync(root, token);
                var state = await runner.ReadLinkedAsync(root, token);
                var task = state.Tasks.Single();
                link ??= task.Link;
                Check(link == task.Link && link.Mode == DelegationMode.Linked && link.RootThreadId == root &&
                    link.ParentThreadId == root && link.ChildThreadId != root && link.ParentRunId == runs[0].Id &&
                    link.CallId == calls[0].Id && link.ParentTaskId == null && link.TargetId == "reviewer" &&
                    !task.ContinueParent && task.SharedUserOrdinals.IsEmpty && !state.Paused &&
                    JsonElement.DeepEquals(JsonSerializer.SerializeToElement(task.Brief, Json), calls[0].Args.GetProperty("brief")));
                Check(run.Input == (item == null ? Prompt : n == 2 ? JsonSerializer.Serialize(task.Brief, Json) : JsonSerializer.Serialize(item, Json)));
                var snapshot = await store.ReadAsync(run.ThreadId, token);
                Check(snapshot.Thread.Id == run.ThreadId && snapshot.LinkedRootId == root && snapshot.Thread.AgentId == (run.ThreadId == root ? "lead" : "reviewer") &&
                    snapshot.Thread.ActiveRunId == null && snapshot.PendingInputs.IsEmpty &&
                    snapshot.Runs.SequenceEqual(runs.Where(r => r.ThreadId == run.ThreadId)) &&
                    snapshot.Messages.Count(m => m.Role == MessageRole.User) == (run.ThreadId == root ? 1 : 0));
                var messages = snapshot.Messages.Where(m => m.RunId == run.Id).ToArray();
                if (n <= 3)
                {
                    step = "control-receipt";
                    var started = events.OfType<ToolStarted>().Single();
                    var ended = events.OfType<ToolEnded>().Single();
                    var invocation = snapshot.Invocations.Single(v => v.RunId == run.Id);
                    var call = messages[^2].Content.OfType<ToolCallBlock>().Single();
                    var reply = (ToolResultBlock)messages[^1].Content.Single();
                    var (id, args) = calls[n - 1];
                    Check(started.CallId == id && started.Name == Name(n) && await started.Dispatched &&
                        events.IndexOf(started) < events.IndexOf(ended) && ended.CallId == id && !ended.IsError &&
                        invocation.Status == InvocationStatus.Succeeded && invocation.Call.Name == Name(n) && invocation.Call.CallId == id &&
                        JsonElement.DeepEquals(args, invocation.Call.Arguments) && invocation.Result?.Text == reply.Text &&
                        call.CallId == id && call.Name == Name(n) && JsonElement.DeepEquals(args, call.Arguments) &&
                        reply.CallId == id && reply.Name == Name(n) && !reply.IsError && reply.Text == ended.Result && reply.Text == "{\"requested\":true}");
                }
                else
                {
                    step = "label";
                    string text = ((TextBlock)messages.Single().Content.Single()).Text;
                    Check(text.Trim() == Label && wire.PiText.ToString() == text && text == string.Concat(events.OfType<TextDelta>().Select(d => d.Text)));
                    await wire.Reconcile(token);
                }
                step = "delivery";
                Check(state.Receipts.SequenceEqual(deliveries.Select((d, i) => new DeliveryReceipt(d, runs[i + 1].Id, RunStatus.Completed, null))));
                if (n < 5)
                {
                    var next = state.Eligible.Single();
                    Check(next.DeliveryId != Guid.Empty && next == state.Pending.Single() && next.Kind == kinds[n - 1] && next.TaskId == link.TaskId &&
                        next.ToThreadId == (n is 1 or 3 ? link.ChildThreadId : root) &&
                        deliveries.All(d => d.DeliveryId != next.DeliveryId && d.Position < next.Position));
                    if (n == 2) Check(next.QuestionId != null && next.QuestionId != Guid.Empty && task.OpenQuestion == new TaskQuestion(next.QuestionId.Value, next.Text!) &&
                        next.Text == calls[1].Args.GetProperty("text").GetString() && task.Status == DelegationStatus.WaitingForParent);
                    if (n == 3) Check(task.OpenQuestion == null && next.QuestionId == deliveries[1].QuestionId && next.Text == bay);
                    if (n == 4) Check(task.Outcome == next.Outcome && next.Outcome?.Text?.Trim() == Label);
                    deliveries.Add(next);
                }
                else Check(state.Eligible.IsEmpty && state.Pending.IsEmpty && task.OpenQuestion == null &&
                    task.Status == DelegationStatus.Completed && task.Outcome == deliveries[^1].Outcome);
                Console.WriteLine($"C2 settled run={run.Id} thread={run.ThreadId} delivery={item?.Kind} id={item?.DeliveryId}");
            }
            step = "duplicate";
            foreach (var d in deliveries)
                await foreach (var _ in runner.DeliverAsync(root, d.DeliveryId, token)) throw new InvalidDataException();
            store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            runner = Runner(store);
            await runner.AttachTaskRootAsync(root, token);
            foreach (var thread in new[] { root, link!.ChildThreadId })
            {
                var after = await store.ReadAsync(thread, token);
                Check(after.Thread.Id == thread && after.Thread.ActiveRunId == null &&
                    after.Thread.AgentId == (thread == root ? "lead" : "reviewer") &&
                    after.Runs.SequenceEqual(runs.Where(r => r.ThreadId == thread)));
            }
            var final = await runner.ReadLinkedAsync(root, token);
            Check(final.Receipts.SequenceEqual(deliveries.Select((d, i) => new DeliveryReceipt(d, runs[i + 1].Id, RunStatus.Completed, null))) &&
                final.Pending.IsEmpty && final.Eligible.IsEmpty && wire.Number == 5);
            Console.WriteLine($"Phase C2 verified mode={wire.Mode} task={link!.TaskId} question={deliveries[1].QuestionId}");
        }
        finally
        {
            try { await wire.Close(); }
            finally { folder.Delete(true); }
        }
    }
}
