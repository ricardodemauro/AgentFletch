using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using static PhaseA;

internal sealed class PhaseC1(string reference)
{
    private const string Lead = "You are lead. For a new ticket call transfer_to_agent once targeting reviewer with historyExchanges 0 and the ticket ID in brief.relevantContext. On receiving a Return brief, reply only with the ticket ID and approval code separated by one space.";
    private readonly string ticket = reference[..10];
    private readonly string code = reference[^10..];
    private string Prompt => $"Get reviewer approval for ticket {ticket}.";
    private string Reviewer => $"You are reviewer. Approve the ticket using code {code}. Call return_to_agent once with the exact ticket ID and approval code together in brief.relevantContext. Fill all five brief fields concisely.";
    private string? leadText;
    private readonly List<(string Id, JsonElement Args)> proposals = [];
    internal static string Name(int n) => n == 1 ? "transfer_to_agent" : "return_to_agent";

    internal static async Task<int> Start(bool offline)
    {
        if (offline)
        {
            await PhaseFixture.Handoff();
            return 0;
        }
        try
        {
            using var ledger = PhaseLedger.Open(OllamaModel, handoff: true);
            using var wire = new PhaseWire(new(), ledger);
            try { await wire.Phase.Run(wire); }
            catch
            {
                Console.Error.WriteLine($"Stopped stage={wire.Stage} request={wire.Number}");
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

    internal void Propose(int n, string id, JsonElement args, string text)
    {
        Check(n == proposals.Count + 1 && n <= 2 && proposals.All(p => p.Id != id));
        if (n == 1)
            Check(args.GetProperty("targetId").ValueEquals("reviewer") &&
                (!args.TryGetProperty("historyExchanges", out var count) || count.GetInt32() == 0) &&
                args.EnumerateObject().All(p => p.Name is "targetId" or "historyExchanges" or "brief"));
        else Check(args.EnumerateObject().Single().Name == "brief");
        var brief = args.GetProperty("brief");
        Check(Encoding.UTF8.GetByteCount(brief.GetRawText()) <= 768 && brief.EnumerateObject().Count() == 5);
        foreach (var field in new[] { "objective", "relevantContext", "priorDecisions", "constraints", "expectedResult" })
            Check(!string.IsNullOrWhiteSpace(brief.GetProperty(field).GetString()));
        string context = brief.GetProperty("relevantContext").GetString()!;
        Check(context.Contains(ticket) && (n == 1 ? !brief.GetRawText().Contains(code) : context.Contains(code)));
        if (n == 1) leadText = text;
        proposals.Add((id, args));
    }

    internal void Compare(int n, JsonElement args) => Check(JsonElement.DeepEquals(proposals[n - 1].Args, args));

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
        Plain(0, "system", n == 2 ? Reviewer : Lead);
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
            Check(tool.GetProperty("type").ValueEquals("function") && tool.GetProperty("function").GetProperty("name").ValueEquals(Name(n)));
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
