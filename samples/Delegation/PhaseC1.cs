using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseC1(string reference)
{
    internal const string BriefInstructions =
        "Put a nested object named brief in the tool arguments. Include all five fields inside brief as short nonempty strings. " +
        "Use objective for the task, relevantContext for the exact ticket ID and parcel facts, priorDecisions for what was already decided, " +
        "constraints for the approval rules, and expectedResult for what the recipient should return.";
    private const string Lead =
        "You coordinate parcel pickups. For a new request, delegate approval once using transfer_to_agent with targetId reviewer and historyExchanges 0. " +
        "The reviewer sees only your brief. Include the weight in kg in relevantContext and request an approval code. " + BriefInstructions +
        " When you receive a Return brief, reply only with the ticket ID and approval code separated by one space.";
    private readonly string ticket = reference[..10];
    private readonly string code = reference[^10..];
    private string Prompt => $"Ticket {ticket} is booked for pickup. The parcel weighs 12 kg. Get reviewer approval under the 15 kg limit.";
    private string Reviewer =>
        $"You are the pickup reviewer. Verify that the parcel weighs at most 15 kg. If eligible, approve it with code {code}. " +
        "Call return_to_agent once. Include the exact ticket ID and approval code together in relevantContext for an approved pickup. " + BriefInstructions;
    private string? leadText;
    private readonly List<(string Id, JsonElement Args)> proposals = [];
    internal static string Name(int n) => n == 1 ? "transfer_to_agent" : "return_to_agent";

    internal static async Task<int> Start(bool offline, bool diagnostic)
    {
        if (offline)
        {
            await PhaseFixture.Handoff();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(OllamaModel, handoff: true, diagnostic: diagnostic);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"Stopped stage={wire.Stage} request={wire.Number} {wire.Transfer!.Report}");
                throw;
            }
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("C1 stopped. Retain consumed approval. Do not retry.");
            return 1;
        }
    }

    // Only fixed categories may cross the diagnostic boundary.
    internal enum Gate
    {
        None, FragmentCount, Index, FunctionShape, CallId, ToolType, ToolName, RepeatedIdentity, ArgumentFragment,
        StreamBoundary, FinishReason, MissingCall, ArgumentsJson, DuplicateCall, Target,
        History, ExtraArgument, BriefObject, BriefSize, Objective, RelevantContext,
        PriorDecisions, Constraints, ExpectedResult, ExtraBriefField, Ticket, Weight, Code, Validated
    }

    internal enum Reason { Invalid, Missing, WrongType, Blank, Limit, Mismatch, Passed }
    internal Gate Field { get; private set; }
    internal Reason Detail { get; private set; }
    internal bool NoDispatch { get; private set; }
    internal string Report => $"schema=c1-v1 gate={Field} reason={Detail} no_dispatch_verified={NoDispatch}";

    internal void At(Gate field, Reason reason = Reason.Invalid) => (Field, Detail) = (field, reason);

    private JsonElement Required(JsonElement parent, string name, Gate field, JsonValueKind kind)
    {
        At(field, Reason.Missing);
        Check(parent.TryGetProperty(name, out var value));
        At(field, Reason.WrongType);
        Check(value.ValueKind == kind);
        return value;
    }

    internal void Propose(int n, string id, JsonElement args, string text, bool linked = false)
    {
        At(Gate.DuplicateCall);
        Check(n == proposals.Count + 1 && n <= 2 && proposals.All(p => p.Id != id));
        At(Gate.ArgumentsJson, Reason.WrongType);
        Check(args.ValueKind == JsonValueKind.Object);
        if (n == 1)
        {
            var target = Required(args, "targetId", Gate.Target, JsonValueKind.String);
            At(Gate.Target, Reason.Mismatch);
            Check(target.ValueEquals("reviewer"));
            if (args.TryGetProperty("historyExchanges", out var count))
            {
                At(Gate.History, Reason.WrongType);
                int history = count.GetInt32();
                At(Gate.History, Reason.Limit);
                Check(history == 0);
            }
        }
        At(Gate.ExtraArgument);
        Check(args.EnumerateObject().All(p => p.Name == "brief" || n == 1 && p.Name is "targetId" or "historyExchanges" ||
            linked && p.Name == "continue_parent" && p.Value.ValueKind == JsonValueKind.False));
        var brief = Required(args, "brief", Gate.BriefObject, JsonValueKind.Object);
        At(Gate.BriefSize, Reason.Limit);
        Check(Encoding.UTF8.GetByteCount(brief.GetRawText()) <= 768);
        foreach (var (name, field) in new[] { ("objective", Gate.Objective), ("relevantContext", Gate.RelevantContext),
            ("priorDecisions", Gate.PriorDecisions), ("constraints", Gate.Constraints), ("expectedResult", Gate.ExpectedResult) })
        {
            var value = Required(brief, name, field, JsonValueKind.String);
            At(field, Reason.Blank);
            Check(!string.IsNullOrWhiteSpace(value.GetString()));
        }
        At(Gate.ExtraBriefField);
        Check(brief.EnumerateObject().Count() == 5);
        string context = brief.GetProperty("relevantContext").GetString()!;
        At(Gate.Ticket, Reason.Mismatch);
        Check(context.Contains(ticket));
        if (n == 1)
        {
            At(Gate.Weight, Reason.Mismatch);
            Check(System.Text.RegularExpressions.Regex.IsMatch(context, @"(?<![\d.])12\s*kg\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));
        }
        At(Gate.Code, Reason.Mismatch);
        Check(n == 1 ? !brief.GetRawText().Contains(code) : context.Contains(code));
        if (n == 1) leadText = text;
        proposals.Add((id, args));
        At(Gate.Validated, Reason.Passed);
    }

    internal void Compare(int n, JsonElement args) => Check(JsonElement.DeepEquals(proposals[n - 1].Args, args));

    // Compare the SDK's outbound declaration against an independent contract.
    internal static bool SchemaMatches(JsonElement parameters, bool transfer, bool linked = false)
    {
        var text = new { type = "string" };
        var brief = new
        {
            type = "object",
            properties = new { objective = text, relevantContext = text, priorDecisions = text, constraints = text, expectedResult = text },
            required = new[] { "objective", "relevantContext", "priorDecisions", "constraints", "expectedResult" },
            additionalProperties = false
        };
        object properties = linked ? new { targetId = text, brief, historyExchanges = new { type = "integer" }, continue_parent = new { type = "boolean" } }
            : transfer ? new { targetId = text, brief, historyExchanges = new { type = "integer" } } : new { brief };
        string[] required = transfer ? ["targetId", "brief"] : ["brief"];
        return JsonElement.DeepEquals(parameters, JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false }));
    }

    internal void Validate(JsonElement root, int n)
    {
        var messages = root.GetProperty("messages");
        Check(proposals.Count == n - 1 && messages.GetArrayLength() == (n == 3 ? 5 : 2));
        void Plain(int index, string role, string content)
        {
            var m = messages[index];
            Check(m.EnumerateObject().Count() == 2 && m.GetProperty("role").ValueEquals(role) &&
                m.GetProperty("content").ValueEquals(content));
        }
        Plain(0, "system", n == 2 ? SystemText("reviewer", Reviewer) : SystemText("lead", Lead));
        if (n != 2) Plain(1, "user", Prompt);
        if (n > 1)
        {
            var label = n == 2 ? "Handoff brief\n" : "Return brief\n";
            var last = messages[n == 2 ? 1 : 4].GetProperty("content").GetString()!;
            Check(last.StartsWith(label, StringComparison.Ordinal));
            Plain(n == 2 ? 1 : 4, "user", last);
            Check(JsonElement.DeepEquals(proposals[^1].Args.GetProperty("brief"), JsonElement.Parse(last[label.Length..])));
        }
        if (n < 3)
        {
            var tool = root.GetProperty("tools").EnumerateArray().Single();
            var definition = tool.GetProperty("function");
            Check(tool.GetProperty("type").ValueEquals("function") && definition.GetProperty("name").ValueEquals(Name(n)) &&
                SchemaMatches(definition.GetProperty("parameters"), n == 1));
            return;
        }
        Check(!root.TryGetProperty("tools", out _) && messages[2].GetProperty("role").ValueEquals("assistant"));
        Check(messages[2].EnumerateObject().All(p => p.Name is "role" or "content" or "tool_calls") &&
            (messages[2].TryGetProperty("content", out var content) ? content.GetString() ?? "" : "") == leadText &&
            messages[3].EnumerateObject().Count() == 3);
        var call = messages[2].GetProperty("tool_calls").EnumerateArray().Single();
        var function = call.GetProperty("function");
        Check(call.GetProperty("type").ValueEquals("function") && call.GetProperty("id").ValueEquals(proposals[0].Id) && function.GetProperty("name").ValueEquals(Name(1)));
        Compare(1, JsonElement.Parse(function.GetProperty("arguments").GetString()!));
        Check(messages[3].GetProperty("role").ValueEquals("tool") &&
            messages[3].GetProperty("tool_call_id").ValueEquals(proposals[0].Id) &&
            messages[3].GetProperty("content").ValueEquals("{\"requested\":true}"));
    }

    internal async Task Run(IChatClient client, PhaseWire wire, CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("phase-c1-");
        try
        {
            var store = await SqliteAgentStore.OpenAsync(directory.FullName, token);
            var lead = new AgentDefinition("lead", Lead, client, limits: new(1, 1, TimeSpan.FromMinutes(3)));
            var reviewer = new AgentDefinition("reviewer", Reviewer, client, limits: new(1, 1, TimeSpan.FromMinutes(3)));
            var registry = new AgentRegistry([new(lead, ["reviewer"]), new(reviewer)]);
            var runner = new AgentRunner(store, registry, [new("lead", "reviewer", 0, 0)], maxSwitchesPerEpisode: 2);
            var thread = (await runner.CreateThreadAsync("lead", token)).Id;
            List<AgentEvent> events = [];
            await foreach (var item in runner.StreamAsync(lead, thread, Prompt, token)) events.Add(item);
            token.ThrowIfCancellationRequested();
            var state = await (await SqliteAgentStore.OpenAsync(directory.FullName, token)).ReadAsync(thread, token);
            var runs = state.Runs;
            if (wire.Diagnostic || wire.Stage == "model-proposal")
            {
                NoDispatch = state.Thread.Id == thread && state.Thread.ActiveRunId == null &&
                    runs.Length == wire.Number && runs[^1] is { Status: RunStatus.Failed, ToolCalls: 0 } &&
                    state.Thread.AgentId == (wire.Number == 2 ? "reviewer" : "lead") &&
                    state.Handoffs is { Pending: null } && state.Handoffs.Changes.Length == wire.Number - 1 &&
                    state.Invocations.All(v => v.RunId != runs[^1].Id) &&
                    !events.Any(e => e.RunId == runs[^1].Id && e is ToolStarted or ToolEnded);
                Check(NoDispatch);
                throw new InvalidDataException();
            }
            var ids = runs.Select(r => r.Id).ToArray();
            Check(wire.Number == 3 && proposals.Count == 2 && runs.Length == 3 && ids.Distinct().Count() == 3 &&
                state.Thread.Id == thread && state.Thread.AgentId == "lead" && state.Thread.ActiveRunId == null &&
                state.PendingInputs.IsEmpty && state.Handoffs is { RootId: "lead", Pending: null, Changes.Length: 2 } &&
                state.Messages.Length == 6 && state.Invocations.Length == 2 &&
                events.Where(e => e is RunStarted or RunEnded).Select(e => e.RunId).SequenceEqual(ids.SelectMany(id => new[] { id, id })) &&
                events.All(e => ids.Contains(e.RunId) && e is not (ToolRejected or RunError)));
            wire.Stage = "ownership";
            for (int i = 0; i < 3; i++)
            {
                var run = runs[i];
                var batch = events.Where(e => e.RunId == run.Id).ToList();
                var result = ((RunEnded)batch.Last()).Result;
                Check(batch[0] is RunStarted start && start.Run.ThreadId == thread && result.Run == run &&
                    run.ThreadId == thread && run.Status == RunStatus.Completed && run.ModelCalls == 1 &&
                    run.ToolCalls == (i == 2 ? 0 : 1) && result.Rejections.IsEmpty &&
                    run.ContinuationOf == (i == 0 ? null : ids[i - 1]) &&
                    (i == 0 ? run.Input == Prompt : JsonElement.DeepEquals(JsonElement.Parse(run.Input), proposals[i - 1].Args.GetProperty("brief"))));
                var messages = state.Messages.Where(m => m.RunId == run.Id).ToArray();
                Check(messages.Length == 3 - i && messages.All(m => m.ThreadId == thread));
                if (i == 0) Check(messages[0].Role == MessageRole.User && ((TextBlock)messages[0].Content.Single()).Text == Prompt);
                if (i == 2)
                {
                    wire.Stage = "answer";
                    var text = ((TextBlock)messages.Single().Content.Single()).Text;
                    Check(result.Handoff == null && messages[0].Role == MessageRole.Assistant &&
                        text == wire.PiText.ToString() && text == string.Concat(batch.OfType<TextDelta>().Select(d => d.Text)) &&
                        text.Trim() == $"{ticket} {code}");
                    break;
                }
                var change = state.Handoffs!.Changes[i];
                var (id, args) = proposals[i];
                var name = Name(i + 1);
                var invocation = state.Invocations.Single(v => v.RunId == run.Id);
                var call = messages[^2].Content.OfType<ToolCallBlock>().Single();
                var reply = (ToolResultBlock)messages[^1].Content.Single();
                var started = batch.OfType<ToolStarted>().Single();
                var ended = batch.OfType<ToolEnded>().Single();
                Check(messages[^2].Role == MessageRole.Assistant && messages[^1].Role == MessageRole.Tool &&
                    result.Handoff is { } published && published.SharedUserOrdinals.IsEmpty &&
                    published with { SharedUserOrdinals = change.SharedUserOrdinals } == change && change.RunId == run.Id && change.CallId == id &&
                    change.FromId == (i == 0 ? "lead" : "reviewer") && change.ToId == (i == 0 ? "reviewer" : "lead") &&
                    change.IsReturn == (i == 1) && change.SharedUserOrdinals.IsEmpty && change.RemainingSwitches == 1 - i &&
                    invocation.Status == InvocationStatus.Succeeded && invocation.Call.CallId == id && invocation.Call.Name == name &&
                    JsonElement.DeepEquals(args, invocation.Call.Arguments) && invocation.Result?.Text == reply.Text &&
                    call.CallId == id && call.Name == name && JsonElement.DeepEquals(args, call.Arguments) &&
                    reply.CallId == id && reply.Name == name && !reply.IsError && reply.Text == "{\"requested\":true}" &&
                    started.Name == name && started.CallId == id && await started.Dispatched && batch.IndexOf(started) < batch.IndexOf(ended) &&
                    ended.CallId == id && !ended.IsError && ended.Result == reply.Text);
            }
            Console.WriteLine($"C1 {wire.Mode} thread={thread} runs={string.Join(",", ids)} lead-reviewer-lead verified, final accounting pending");
            await wire.Reconcile(token);
            Console.WriteLine("Phase C1 verified");
        }
        finally
        {
            try { await wire.Close(); }
            finally { directory.Delete(true); }
        }
    }
}
