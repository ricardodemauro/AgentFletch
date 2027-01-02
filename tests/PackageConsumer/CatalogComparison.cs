using System.Text.Json;
using AgentFletch;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

// The transport can only observe a synthetic in-memory note. No web or local file tool.
internal static class CatalogComparison
{
    private const string Skill = "note-v1";
    private const string Recipe = "For the required version, use lookup with input note. " +
        """If lookup is deferred use call_tool with {"name":"lookup","arguments":{"input":"note"}}.""";
    private const string Fact = "Required version: 371";

    private sealed class Lookup : ITool<string, string>
    {
        public string Name => "lookup";
        public string Description => "Read the required version from the synthetic note. Input must be note.";
        public ToolContext? Receipt { get; private set; }

        public ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            if (input != "note" || Receipt != null) throw new InvalidOperationException();
            Receipt = context;
            return ValueTask.FromResult(Fact);
        }
    }

    public static async Task RunAsync(IChatClient client, bool hybrid, CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var note = new Lookup();
            File.WriteAllText(Path.Join(root.CreateSubdirectory(Skill).FullName, "SKILL.md"), Recipe);
            var store = new InMemoryAgentStore();
            var runner = new AgentRunner(store);
            var thread = await runner.CreateThreadAsync("reader", token);
            bool Allowed(ToolContext context, ToolCallBlock call) =>
                context.ThreadId == thread.Id && call.Name switch
                {
                    "lookup" => note.Receipt == null && call.Arguments.GetProperty("input").GetString() == "note",
                    "list_skills" or "load_skill" => hybrid,
                    _ => false
                };
            var definition = new AgentDefinition("reader",
                "Use the provided tools, one per response. If skills are available to discover, list them first and load the relevant one. Return just the required version number.",
                client, [note], new(maxModelCalls: 4, maxToolCalls: 3, timeout: TimeSpan.FromMinutes(6)),
                Allowed, new() { ContextBudget = new(8192, 1536), ToolErrors = new() });
            var registration = new AgentRegistration(definition, allowedSkills: [Skill], skillRoot: root.FullName)
            {
                OnDemand = hybrid ? new([new(Skill, "Find the required version in a note.") { DeferredTools = ["lookup"] }],
                    (context, id) => context.ThreadId == thread.Id && id == Skill)
                { MayDisclose = (context, name) => context.ThreadId == thread.Id && name == "lookup" } : null
            };
            var agent = new AgentRegistry([registration]).Get("reader").Definition;
            var result = await runner.RunAsync(agent, thread.Id, "What version does the note require?", token);
            var state = await store.ReadAsync(thread.Id, token);
            string[] names = hybrid ? ["list_skills", "load_skill", "lookup"] : ["lookup"];
            if (result.Run.Status != RunStatus.Completed || result.Run.ModelCalls != names.Length + 1 ||
                result.Messages[^1].Content is not [TextBlock answer] || answer.Text.Trim() != "371" ||
                !state.Invocations.Select(i => i.Call.Name).SequenceEqual(names) ||
                state.Invocations.Any(i => i.RunId != result.Run.Id || i.Status != InvocationStatus.Succeeded ||
                    i.Result?.CallId != i.Call.CallId || i.Result.Name != i.Call.Name || i.Result.IsError) ||
                note.Receipt != new ToolContext(thread.Id, result.Run.Id, state.Invocations[^1].Call.CallId) ||
                state.Invocations[^1].Result!.Text != JsonSerializer.Serialize(Fact))
                throw new InvalidDataException("Unexpected catalog outcome or receipt.");
        }
        finally { root.Delete(true); }
    }

    public static async Task VerifyAsync(CancellationToken token)
    {
        static ChatScript Call(string id, string name, Dictionary<string, object?> arguments) =>
            new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)])
            { FinishReason = ChatFinishReason.ToolCalls }]);
        var done = new ChatScript([new(ChatRole.Assistant, "371") { FinishReason = ChatFinishReason.Stop }]);
        var input = new Dictionary<string, object?> { ["input"] = "note" };
        foreach (bool hybrid in new[] { false, true })
        {
            using var model = hybrid
                ? new ScriptedChatClient(Call("a", "list_skills", []), Call("b", "load_skill", new() { ["skill_id"] = Skill }),
                    Call("c", "call_tool", new() { ["name"] = "lookup", ["arguments"] = input }), done)
                : new ScriptedChatClient(Call("c", "lookup", input), done);
            await RunAsync(model, hybrid, token);
            string[] expected = hybrid ? ["call_tool", "list_skills", "load_skill"] : ["lookup"];
            string? first = null;
            foreach (var request in model.Requests)
            {
                var tools = request.Options!.Tools!.Cast<AIFunctionDeclaration>().OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
                var schema = JsonSerializer.Serialize(tools.Select(t => new { t.Name, t.Description, t.JsonSchema }));
                first ??= schema;
                if (!tools.Select(t => t.Name).SequenceEqual(expected) || schema != first)
                    throw new InvalidDataException("Catalog drift.");
            }
            var messages = model.Requests[^1].Messages.SelectMany(m => m.Contents).ToArray();
            var outer = messages.OfType<FunctionCallContent>().Single(c => c.CallId == "c");
            if (outer.Name != (hybrid ? "call_tool" : "lookup") ||
                messages.OfType<FunctionResultContent>().Single(r => r.CallId == outer.CallId).Result is not string fact ||
                fact != JsonSerializer.Serialize(Fact))
                throw new InvalidDataException("Unpaired catalog result.");
        }
    }
}
