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
        const string skill = "scheduling-v1";
        VerifyExamples(File.ReadAllText(Path.Combine(skills, skill, "SKILL.md")), tools.Tools);
        static ChatScript Invoke(string id, string name, Dictionary<string, object?> args) =>
            new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(id, name, args)]) { FinishReason = ChatFinishReason.ToolCalls }]);
        static ChatScript Finish() => new([new ChatResponseUpdate(ChatRole.Assistant, "Checked") { FinishReason = ChatFinishReason.Stop }]);

        // Even installing the native objects without the skill menu exposes no direct operation.
        using (var advice = new ScriptedChatClient(Invoke("guess", "list_agents", []), Finish()))
        {
            var adviser = new AgentDefinition("Other", "Explain only", advice, tools.Tools);
            var outcome = await runner.RunAsync(adviser, wrong.Id, intent);
            if (advice.Requests.Any(r => r.Options?.Tools?.Count > 0) ||
                outcome.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>().Single() is not { IsError: true })
                throw new InvalidOperationException();
        }

        async Task<Reply> Call(string name, object args, string expected = "ok", DraftTools? scope = null, AgentThread? other = null, bool blocked = false)
        {
            scope ??= tools;
            using var model = new ScriptedChatClient(
                Invoke("list", "list_skills", []),
                Invoke("load", "load_skill", new() { ["skill_id"] = skill }),
                Invoke("call", "call_tool", new() { ["name"] = name, ["arguments"] = JsonSerializer.SerializeToElement(args, json) }),
                Finish());
            var target = other ?? thread;
            var planner = new AgentDefinition(target.AgentId, "Plan only", model, scope.Tools);
            var agent = new AgentRegistry([new AgentRegistration(planner, allowedSkills: [skill], skillRoot: skills)
                { OnDemand = scope.Menu }]).Get(planner.Id).Definition;
            var events = await runner.StreamAsync(agent, target.Id, intent).ToListAsync();
            if (model.Requests.Length != 4 || model.Requests.Any(r =>
                !r.Options!.Tools!.Select(t => t.Name).SequenceEqual(["list_skills", "load_skill", "call_tool"])) ||
                events.Last() is not RunEnded { Result.Run.Status: RunStatus.Completed } end)
                throw new InvalidOperationException(name);
            var outputs = end.Result.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>().ToArray();
            if (blocked)
            {
                if (outputs is not [{ Text: "[]" }, { IsError: true }, { IsError: true }] ||
                    events.OfType<ToolStarted>().Any(e => e.CallId != "list"))
                    throw new InvalidOperationException("Unexpected disclosure");
                return new("blocked");
            }
            if (outputs is not [{ IsError: false }, { IsError: false }, { IsError: false, CallId: "call" } result] ||
                result.Name != name || result.Text.Contains("PRIVATE") || result.Text.Contains("HIDDEN"))
                throw new InvalidOperationException(name);
            var disclosure = JsonElement.Parse(outputs[1].Text);
            if (!disclosure.GetProperty("instructions").GetString()!.Contains("What is a schedule?") ||
                !disclosure.GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").ValueEquals(name) &&
                    t.GetProperty("jsonSchema").ValueEquals(agent.ToolRegistry[name].Declaration.JsonSchema.GetRawText())))
                throw new InvalidOperationException("Missing tool contract");
            var reply = JsonSerializer.Deserialize<Reply>(result.Text, json)!;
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
        await Call("create_schedule", create, denied, other: wrong, blocked: true);
        await Call("create_schedule", create, denied, Tools(owner, DateTimeOffset.UtcNow), blocked: true);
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
        await Call("archive_schedule", archive, denied, blocked: true);
        authorized = true;
        await Call("archive_schedule", archive);
        await Call("archive_schedule", archive);
        var address = new ScheduleAddress(owner, second.Id);
        if ((await ledger.ReadAsync(address)) is not { State: ScheduleState.Archived, Version: 3, Permit: null } ||
            (await ledger.RevisionAsync(new(owner, id), 1)).Title != plan.Title ||
            (await ledger.HistoryAsync(address, 0, 10)).Count != 3) throw new InvalidOperationException();
    }

    private static void VerifyExamples(string recipe, IReadOnlyList<ITool> tools)
    {
        var contracts = tools.ToDictionary(t => t.Name, t => t.InputType);
        var strict = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false,
            PropertyNameCaseInsensitive = false,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        };
        var examples = recipe.Split("`call_tool(").Skip(1).Select(s => s.Split(")`")[0])
            .Concat(recipe.Split("```json").Skip(1).Select(s => s.Split("```")[0]));
        foreach (var example in examples)
        {
            var envelope = JsonElement.Parse(example.Replace("<fresh UUID>", Guid.NewGuid().ToString())
                .Replace("<schedule UUID>", Guid.NewGuid().ToString()), new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (envelope.EnumerateObject().Count() != 2 ||
                !contracts.Remove(envelope.GetProperty("name").GetString()!, out var type) ||
                envelope.GetProperty("arguments").Deserialize(type, strict) == null)
                throw new InvalidDataException("Invalid scheduling example.");
        }
        if (contracts.Count != 0) throw new InvalidDataException("Missing scheduling example.");
    }
}
