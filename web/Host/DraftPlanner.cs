using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using static AgentFletch.Scheduling.Sqlite.DraftTools;

// Local command interpreter. Only the owner's current input selects the operation.
// Tool results, draft instructions and conversation history never become commands.
internal sealed class DraftPlanner(ChatResponse? response = null) : LocalControlClient
{
    internal const string Label = "Schedule planner · local";
    private const string Recipe = "scheduling-v1";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly string[] Names = ["list_skills", "load_skill", "list_agents", "list_schedules",
        "get_schedule", "create_schedule", "update_schedule", "archive_schedule"];

    internal static DraftPlanner Local(string text) => new(Say(text));
    internal static bool Known(ThreadSnapshot state, bool retired) =>
        state.Invocations.All(i => Names.Contains(i.Call.Name) || state.Thread.AgentId == CloudPlanner.Label && i.Call.Name == "call_tool" &&
            (i.Status == InvocationStatus.Rejected ||
             // A refused proxy can be checkpointed before its rejection result.
             retired && i is { Status: InvocationStatus.Pending, StartedUtc: null, EndedUtc: null, Result: null } &&
             state.Thread.ActiveRunId == i.RunId && state.Runs.LastOrDefault() is { Status: RunStatus.Running } run &&
             run.Id == i.RunId && i == state.Invocations[^1])) &&
        state.Messages.SelectMany(m => m.Content).All(b => b is TextBlock ||
            b is ToolCallBlock c && (Names.Contains(c.Name) || state.Thread.AgentId == CloudPlanner.Label && c.Name == "call_tool") ||
            b is ToolResultBlock r && (Names.Contains(r.Name) || state.Thread.AgentId == CloudPlanner.Label && r.Name == "call_tool"));

    internal static async Task<PiDispatcher> Bind(SqliteAgentStore store, Models models, string directory,
        Guid thread, CancellationToken session, CloudPlanner? cloud)
    {
        if (!session.CanBeCanceled) throw new InvalidOperationException();
        var ledger = new SqliteScheduleLedger(store);
        var owner = await SchedulePanel.IdentityAsync(directory, ledger);
        var registry = new AgentRegistry([new(models.DraftAgents["Outline"])]);
        var caller = cloud == null ? Label : CloudPlanner.Label;
        bool Granted() => !session.IsCancellationRequested && Conversations.CatalogAgent(directory, thread) == caller;
        var scope = new DraftTools(ledger, owner, thread, caller, registry,
            [new("Outline", "Outline", "Organize supplied points")], DateTimeOffset.UtcNow.AddHours(8),
            id => id == caller && Granted(), target => models.DraftAgents.GetValueOrDefault("Outline") == target.Definition);
        var agent = cloud?.Profile(store, thread, owner, scope, session, Granted, models.PlanClient!) ?? new AgentDefinition(Label, "Plan inactive weekly Outline drafts only.", new DraftPlanner(), scope.Tools,
            new RunLimits(maxModelCalls: 6, maxToolCalls: 5, timeout: TimeSpan.FromSeconds(30), maxInputChars: 1024, maxQueuedInputs: 0),
            (context, _) => context.ThreadId == thread && Granted(),
            new AgentMiddleware(model: [async (context, next, token) =>
            {
                var state = await store.ReadAsync(thread, token);
                if (!Granted() || context.Run.ThreadId != thread || state.Thread.ActiveRunId != context.Run.RunId ||
                    state.Runs.LastOrDefault() is not { } run || run.Id != context.Run.RunId) return;
                next(new DraftPlanner(Decide(run.Input, state.Invocations.Where(i => i.RunId == run.Id).ToArray())));
            }]));
        var registration = new AgentRegistration(agent, allowedSkills: [Recipe],
            skillRoot: Path.Combine(AppContext.BaseDirectory, "Skills"))
        { OnDemand = scope.Menu };
        return new PiDispatcher(store, new AgentRegistry([registration]).Get(caller).Definition,
            cloud == null ? new PiModel("local", "mock", caller) : new PiModel("openai-completions", "Ollama", "gpt-oss:120b"));
    }

    private static ChatResponse Say(string text) => new(new ChatMessage(ChatRole.Assistant, text))
    { FinishReason = ChatFinishReason.Stop };
    private static ChatResponse Call(string name, Dictionary<string, object?> args) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
        { FinishReason = ChatFinishReason.ToolCalls };
    private static ChatResponse Invoke(string name, object args) =>
        Call("call_tool", new() { ["name"] = name, ["arguments"] = JsonSerializer.SerializeToElement(args, Json) });

    private static ChatResponse Decide(string input, ToolInvocation[] calls)
    {
        var parts = input.Split('|', StringSplitOptions.TrimEntries);
        var command = parts[0];
        var count = command switch
        {
            "list" => parts.Length == 2 ? 2 : 1,
            "show" => 2,
            "create" => 6,
            "edit" => 8,
            "archive" => 3,
            _ => 0
        };
        var existing = command is "show" or "edit" or "archive";
        Guid id = default;
        long version = 0;
        int offset = 0;
        if (parts.Length != count || parts.Any(string.IsNullOrWhiteSpace) ||
            existing && !Guid.TryParseExact(parts[1], "D", out id) ||
            command is "edit" or "archive" && (!long.TryParse(parts[2], out version) || version < 1) ||
            command == "list" && count == 2 && (!int.TryParse(parts[1], out offset) || offset < 0))
            return Say("Try list, show | ID, archive | ID | version, or " +
                "create | title | Europe/Lisbon | 09:00 | 1,3 | instructions. For edits replace create with edit | ID | version.");

        if (calls.Any(c => c.Status != InvocationStatus.Succeeded || c.Result is not { IsError: false } r ||
            r.CallId != c.Call.CallId || r.Name != c.Call.Name))
            return Say("Unable to confirm. Check Schedules before doing anything else.");
        if (calls.Length == 0) return Call("list_skills", []);
        if (calls[0].Call.Name != "list_skills" ||
            calls.Length >= 2 && calls[1].Call.Name != "load_skill" ||
            calls.Length >= 3 && calls[2].Call.Name != "list_agents")
            throw new InvalidDataException();
        if (calls.Length == 1) return Call("load_skill", new() { ["skill_id"] = Recipe });
        if (calls.Length == 2) return Invoke("list_agents", new Empty());
        var reply = JsonSerializer.Deserialize<Reply>(calls[^1].Result!.Text, Json)!;
        if (reply.Code != "ok") return Say(reply.Code switch
        {
            "invalid_check_plan" => "Check the plan, including day numbers, time and IANA zone.",
            "conflict_refresh_before_acting" => "Conflict. Check the current version in Schedules before editing.",
            _ => "Draft unavailable. Check your access and the draft ID."
        });
        if (calls.Length == 3)
        {
            if (reply.PlanningOnly is not [{ Id: "Outline" }]) return Say("Outline is unavailable.");
            if (command == "list") return Invoke("list_schedules", new DraftTools.Page(offset));
            if (existing) return Invoke("get_schedule", new Lookup(id));
        }
        if (reply.Ids is { } ids)
            return Say((ids.Length == 0 ? "No planner drafts on this page." : "Planner drafts — use show | ID\n\n" +
                string.Join("\n\n", ids.Select(i => $"{i}"))) + (reply.Next is int n ? $"\n\nNext: list | {n}" : ""));
        if (reply.Draft is { } draft)
        {
            if (command == "show" || calls[^1].Call.Name != "get_schedule")
                return Say($"{draft.State} · Revision {draft.Revision} · Version {draft.Version}\n\n" +
                    $"ID {draft.Id} · Outline · {draft.Plan.Time} {draft.Plan.Zone} · Days {string.Join(",", draft.Plan.Days)}\n\n" +
                    $"{draft.Plan.Title}\n{draft.Plan.Instruction}\n\nCheck Schedules for the full plan and history.");
            if (draft.Id != id || draft.Version != version || draft.State != "Paused")
                return Say("Draft changed or archived. Check the current version before acting.");
        }
        if (command == "create" ? calls.Length != 3 :
            command is not ("edit" or "archive") || calls.Length != 4 || reply.Draft == null)
            throw new InvalidDataException();
        // Repeating the same normalized command cannot allocate another draft.
        var operation = new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)).AsSpan(0, 16));
        if (command == "archive") return Invoke("archive_schedule", new Archive(operation, id, version));
        var days = parts[^2].Split(',');
        if (days.Length > 7 || days.Any(d => d.Length != 1 || d[0] is < '0' or > '6') || days.Distinct().Count() != days.Length)
            return Say("Choose unique days from 0 (Sunday) to 6 (Saturday).");
        var plan = new Plan(parts[^5], parts[^1], parts[^4], parts[^3], days.Select(d => d[0] - '0').ToArray(),
            reply.Draft?.Plan.Timeout ?? 20, reply.Draft?.Plan.CatchUp ?? 60);
        return command == "create" ? Invoke("create_schedule", new Create(operation, "Outline", plan))
            : Invoke("update_schedule", new Update(operation, id, version, plan));
    }

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => Task.FromResult(response ?? throw new InvalidOperationException());
}
