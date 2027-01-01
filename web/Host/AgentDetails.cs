using AgentFletch;
using AgentFletch.Tools.Todo;

internal sealed record AgentSkill(string Id, string Label, string Scope);

// Presentation only. Iterate current choices, never history-only bindings or the global skill roots.
internal sealed record AgentDetails(string Agent, string Kind, string[] ModelIds, string? FixedModel,
    string? Workspace, AgentSkill[] Skills, string Direct, string Deferred, string Guidance)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Display { get; init; }

    internal static AgentDetails[] List(Models models) => [.. models.Choices().Select(agent => Describe(models, agent))];

    private static AgentDetails Describe(Models models, string agent)
    {
        if (models.Bindings.TryGetValue(agent, out var binding) && binding.DefinitionId.HasValue)
        {
            if (binding.LocalLink)
                return new AgentDetails(agent, "local-link", [], "Local scripted", null, [Skill("delegation-v1", "Parent")],
                    "None", "delegate_task → Outline", "One linked assignment. Only your notes and a fixed brief are shared. No history, files or network.")
                { Display = binding.Display };
            if (binding.Destination != null)
                return new AgentDetails(agent, "session", [], binding.Destination, null, [], "None", "None",
                    "Tool-free. Sends this agent’s identity, instructions, messages and recent history. Session approval only.")
                { Display = binding.Display };
            if (binding.Scope is { } scope)
            {
                var guidance = (scope.Alias != null ? "Send read README.md to preview up to 20 lines. " : "") +
                    (!scope.Skills.IsEmpty ? "Send skill to view the approved recipe. " : "") +
                    "Local commands only. Saved instructions are ignored. Access ends on sign-out or restart.";
                return new AgentDetails(agent, "reader", [], "Local reader · No key", scope.Alias,
                    [.. scope.Skills.Select(id => Skill(id, "On demand"))],
                    string.Join(", ", scope.Readers.Select(Operation).Concat(scope.Skills.IsEmpty ? [] : new[] { "load recipe" })),
                    "None", guidance)
                { Display = binding.Display };
            }
            return new AgentDetails(agent, "custom", [], "Local Outline · No key", null, [], "None", "None",
                "Outline numbers lines locally. It does not interpret saved instructions.")
            { Display = binding.Display };
        }
        var routes = models.Options.Select(m => models.Bindings.TryGetValue($"{agent}/{m.Id}", out var route) ? route : null)
            .OfType<Binding>().ToArray();
        // Show only operations shared by every selectable route for this profile.
        var direct = (routes.FirstOrDefault()?.DirectTools ?? [])
            .Where(name => routes.All(route => route.DirectTools?.Contains(name) == true)).Select(Operation).ToArray();
        var fixedRoute = models.Options.SingleOrDefault(m => m.Id == DirectoryProfile.Route);
        var edge = models.ReviewsByRoute.Keys.SingleOrDefault(e => e.Label == agent);

        AgentDetails Card(string kind, string guidance, string? operations = null, string deferred = "None",
            string? workspace = null, AgentSkill[]? skills = null, bool hosted = false) =>
            new(agent, kind, [.. routes.Select(route => route.Model!.Id)],
                hosted ? $"{fixedRoute!.Provider} · {fixedRoute.Label}" : routes.Length == 0 ? "Local demo · No key" : null,
                workspace, skills ?? [], operations ?? (direct.Length == 0 ? "None" : string.Join(", ", direct)), deferred, guidance);

        if (edge != null)
        {
            var registry = models.ReviewsByRoute[edge];
            var parent = registry.Get(edge.Marker);
            var child = registry.Get(edge.Child);
            string Roles(Func<AgentRegistration, string> show) => $"{edge.Parent}: {show(parent)}. {edge.Child}: {show(child)}.";
            static string AfterLoad(AgentRegistration role) => role.OnDemand == null ? "none" :
                string.Join(", ", role.OnDemand.Entries.SelectMany(e => e.DeferredTools).Select(Operation));
            static IEnumerable<AgentSkill> Skills(AgentRegistration role, string name) =>
                role.AllowedSkills.Select(id => Skill(id, name));
            return Card("review", "Read-only files. Only the lead can save checks after the report with a new [plan] request.",
                Roles(role => DirectTools(role.Definition.Tools)), Roles(AfterLoad), edge.Workspace,
                [.. Skills(parent, edge.Parent), .. Skills(child, edge.Child)], true);
        }

        if (models.Workspace is { } project && project.Choices.TryGetValue(agent, out var skills))
            return Card("workspace", "Read-only files. Start with [plan] to allow a checklist replacement in this chat.",
                workspace: project.Alias, skills: [.. skills.Select(id => Skill(id))]);

        if (models.Notes is { } editor && agent == editor.Label)
            return Card("editor", "Only approved notes. Create or edit requires your approval of the exact change.",
                "List and read approved notes", workspace: editor.Alias, hosted: true);

        return agent switch
        {
            Models.Assistant or Models.Editor => Card("chat", "Text only. Sending shares messages, instructions and recent history with the selected endpoint."),
            Models.Personal or Models.CloudList => Card("chat", "Ask to update this chat’s list. No file access."),
            DirectoryProfile.Agent => Card("chat", "Only the synthetic record is available."),
            DraftPlanner.Label or CloudPlanner.Label => Card("planner",
                agent == CloudPlanner.Label ? "Review sharing and changes before approval. No activation." :
                "Explicit commands can change inactive drafts. No activation.",
                deferred: "Discover planning agents and manage weekly Outline drafts", skills: [Skill("scheduling-v1")], hosted: agent == CloudPlanner.Label),
            SkillProposal.Label => Card("proposal", "Approve the exact draft before saving. No activation.", hosted: true),
            SkillAuthor.Label => Card("author", "Only the explicit draft command creates a file. No activation.",
                "Create one inactive draft", skills: [Skill("skill-creator")]),
            Researcher.Label => Card("research", "Synthetic data only. No live lookup.",
                deferred: "Search and fetch approved metadata", skills: [Skill("ddgs-docs")]),
            Reviews.Label => Card("panel", "Scripted handoff and return.", "Transfer and return"),
            Plans.Label or Plans.BackgroundLabel => Card("panel", "Scripted task with parent clarification.",
                agent == Plans.Label ? "Linked delegation" : "Background delegation"),
            ChecklistClient.Agent => Card("demo", "A new plan replaces the list for this chat.", "Checklist"),
            "Outline" or "Echo" => Card("demo", "Text stays on this computer. No external requests."),
            _ => throw new InvalidOperationException("Missing agent presentation.")
        };
    }

    private static AgentSkill Skill(string id, string? role = null) => id switch
    {
        "test-plan-v1" => new(id, "Test plan v1", role ?? "Agent"),
        "project-brief-v1" => new(id, "Project brief v1", role == null ? "Shared" : $"{role} · Shared"),
        "delegation-v1" => new(id, "Delegation v1", $"{role} · On demand"),
        "scheduling-v1" => new(id, "Scheduling v1", "On demand"),
        "ddgs-docs" => new(id, "DDGS docs", "On demand"),
        "skill-creator" => new(id, "Skill creator", "Agent"),
        _ => throw new InvalidOperationException("Unknown review skill.")
    };

    private static string DirectTools(IEnumerable<ITool> tools) =>
        string.Join(", ", tools.Where(tool => tool is not IDeferredTool).Select(tool => Operation(tool.Name)));

    private static string Operation(string name) => name switch
    {
        DirectoryProfile.Lookup => "directory lookup",
        "glob" => "find files",
        "grep" => "search text",
        "read_file" => "read files",
        TodoTool.ToolName => "checklist",
        "list_agents" => "list agents",
        "delegate_task" => "assign linked task",
        "detach_task" => "assign background task",
        "transfer_to_agent" => "transfer",
        "return_to_agent" => "return",
        "ask_parent" => "ask lead",
        "answer_child" => "answer reviewer",
        _ => throw new InvalidOperationException("Unknown review operation.")
    };
}
