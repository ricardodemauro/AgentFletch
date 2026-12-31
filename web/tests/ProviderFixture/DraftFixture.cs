using System.Text.Json;
using AgentFletch;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;
using static AgentFletch.Scheduling.Sqlite.DraftTools;

internal static class DraftFixture
{
    internal static async Task Run(string directory)
    {
        var store = await SqliteAgentStore.OpenAsync(directory);
        var ledger = new SqliteScheduleLedger(store);
        if (await ledger.HasSchedulesAsync()) throw new InvalidOperationException();
        var owner = await SchedulePanel.IdentityAsync(directory, ledger);
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync("Planner");
        var wrong = await runner.CreateThreadAsync("Other");
        var registry = new AgentRegistry([new(new AgentDefinition("Outline","PRIVATE",new OutlineClient())),
            new(new AgentDefinition("Echo","HIDDEN",new EchoClient()))]);
        bool present = true, authorized = true;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);
        DraftTools Tools(Guid actor, DateTimeOffset end) => new(ledger, actor, thread.Id, "Planner", registry,
            [new("Outline", "Outline", "Arrange supplied points")], end, id => authorized && id == "Planner", a => present && a == registry.Get("Outline"));
        var tools = Tools(owner, expiry);
        var json = JsonSerializerOptions.Web;
        const string intent = "Draft a weekly Monday 09:00 Europe/Lisbon outline of the supplied status points. Do not enable.";
        var skills = Path.Combine(AppContext.BaseDirectory, "Skills");
        AgentDefinition Resolve(AgentDefinition definition, bool enabled) =>
            new AgentRegistry([new AgentRegistration(definition, allowedSkills: enabled ? ["scheduling-v1"] : [], skillRoot: skills)])
                .Get(definition.Id).Definition;

        static bool HasRecipe(ChatRequest request) => request.Messages.Single(m => m.Role == ChatRole.System)
            .Text.Contains("## Skill: scheduling-v1", StringComparison.Ordinal);

        using (var advice = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, "Ask the owner")
            { FinishReason = ChatFinishReason.Stop }])))
        {
            var adviser = Resolve(new AgentDefinition("Other", "Explain only", advice), true);
            await runner.RunAsync(adviser, wrong.Id, intent);
            var request = advice.Requests.Single();
            if (!HasRecipe(request) || request.Options?.Tools?.Count > 0) throw new InvalidOperationException();
        }

        async Task<Reply> Call(string name, object args, string expected = "ok", DraftTools? scope = null, AgentThread? other = null)
        {
            var data = JsonSerializer.SerializeToElement(args, json).Deserialize<Dictionary<string, object?>>()!;
            using var model = new ScriptedChatClient(
                new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call", name, data)]) { FinishReason = ChatFinishReason.ToolCalls }]),
                new([new ChatResponseUpdate(ChatRole.Assistant, "Checked") { FinishReason = ChatFinishReason.Stop }]));
            var target = other ?? thread;
            var agent = Resolve(new AgentDefinition(target.AgentId, "Plan only", model, (scope ?? tools).Tools), other == null);
            var events = await runner.StreamAsync(agent, target.Id, intent).ToListAsync();
            if (model.Requests.Any(r => HasRecipe(r) != (other == null)) ||
                events.OfType<ToolEnded>().SingleOrDefault() is not { IsError: false } result ||
                events.Last() is not RunEnded { Result.Run.Status: RunStatus.Completed } ||
                result.Result.Contains("PRIVATE") || result.Result.Contains("HIDDEN"))
                throw new InvalidOperationException(name);
            var reply = JsonSerializer.Deserialize<Reply>(result.Result, json)!;
            if (reply.Code != expected) throw new InvalidOperationException(name + " " + reply.Code);
            return reply;
        }

        const string denied = "unavailable_check_access", stale = "conflict_refresh_before_acting";
        var agents = await Call("list_agents", new Empty());
        if (agents.PlanningOnly is not [{ Id: "Outline" }] || !(await Call("list_agents", new Empty())).PlanningOnly!.SequenceEqual(agents.PlanningOnly))
            throw new InvalidOperationException();
        var plan = new Plan("Monday status", "Outline the supplied status points.", "Europe/Lisbon", "09:00", [1]);
        var create = new Create(Guid.NewGuid(), "Outline", plan);
        await Call("create_schedule", create with { Agent = "Echo" }, denied);
        await Call("create_schedule", create with { Plan = plan with { Days = [7] } }, "invalid_check_plan");
        await Call("create_schedule", create, denied, other: wrong);
        await Call("create_schedule", create, denied, Tools(owner, DateTimeOffset.UtcNow));
        var first = (await Call("create_schedule", create)).Draft!;
        var id = first.Id;
        if ((await Call("create_schedule", create)).Draft!.Id != id ||
            !(await Call("list_schedules", new DraftTools.Page())).Ids!.SequenceEqual([id])) throw new InvalidOperationException();
        await Call("create_schedule", create with { Plan = plan with { Title = "Different" } }, stale);
        var lookup = new Lookup(id);
        await Call("get_schedule", lookup, denied, Tools(Guid.NewGuid(), expiry));
        var change = new Update(Guid.NewGuid(), id, first.Version, plan with { Title = "Monday outline" });
        present = false;
        if ((await Call("list_agents", new Empty())).PlanningOnly!.Length != 0) throw new InvalidOperationException();
        await Call("update_schedule", change, denied);
        present = true;
        await Call("update_schedule", change);
        await Call("update_schedule", change);
        await Call("update_schedule", change with { Operation = Guid.NewGuid() }, stale);
        var updated = (await Call("get_schedule", lookup)).Draft!;
        if (updated is not { State: "Paused", Revision: 2, Version: 3, Plan.Time: "09:00" }) throw new InvalidOperationException();
        var second = (await Call("create_schedule", create with { Operation = Guid.NewGuid() })).Draft!;
        var archive = new Archive(Guid.NewGuid(), second.Id, second.Version);
        authorized = false;
        await Call("archive_schedule", archive, denied);
        authorized = true;
        await Call("archive_schedule", archive);
        await Call("archive_schedule", archive);
        var address = new ScheduleAddress(owner, second.Id);
        if ((await ledger.ReadAsync(address)) is not { State: ScheduleState.Archived, Version: 3, Permit: null } ||
            (await ledger.RevisionAsync(new(owner, id), 1)).Title != plan.Title ||
            (await ledger.HistoryAsync(address, 0, 10)).Count != 3) throw new InvalidOperationException();
    }
}
