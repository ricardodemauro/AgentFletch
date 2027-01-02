using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;

// The only local export. Startup rotates its generation even when the operator
// selects the same target. No client-provided agent or recipe is resolved here.
internal sealed class OwnerLink
{
    internal const string Target = "Outline";
    private const string Prefix = "linked-v1-" + Target + "-";
    private readonly Guid generation = Guid.NewGuid();
    internal RevisionLink Route { get; }
    private OwnerLink() => Route = new(Target, generation);
    internal object Menu => new { target = Target, generation, Route.ProfileId };

    internal static OwnerLink? Configure() => Environment.GetEnvironmentVariable("AGENTFLETCH_OWNER_LINK") switch
    {
        null => null,
        "outline-v1" => new(),
        _ => throw new InvalidOperationException("Unknown local delegation export.")
    };

    internal static bool Known(string profile) => profile.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(profile.AsSpan(Prefix.Length), "N", out var id) && id != Guid.Empty && profile == Prefix + id.ToString("N");

    internal bool Matches(string profile, string menu, string target) =>
        profile == Route.ProfileId && menu == generation.ToString() && target == Target;

    internal async Task<Plans> Bind(SqliteAgentStore store, AgentRevision row, string directory,
        CancellationToken access, CancellationToken stopping)
    {
        var (runner, parent) = await Route.ResolveAsync(store, row.Binding, new Script(false), new Script(true),
            Path.Combine(AppContext.BaseDirectory, "Skills"), current => current.Binding == row.Binding ? access : default,
            stopping, access);
        return new Plans(store, directory, id => !access.IsCancellationRequested &&
            Conversations.CatalogAgent(directory, id) == row.Binding, access, runner, parent);
    }

    internal const string Input = "Number these notes:\n";
    private sealed class Script(bool child) : LocalControlClient
    {
        private static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text))
        { FinishReason = ChatFinishReason.Stop };

        private static ChatResponse Call(string name, Dictionary<string, object?> args) =>
            new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args)]))
            { FinishReason = ChatFinishReason.ToolCalls };

        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var last = messages.Last();
            if (child)
            {
                using var brief = JsonDocument.Parse(last.Text.Split('\n')[1]);
                var note = brief.RootElement.GetProperty("relevantContext").GetString()!;
                return await new OutlineClient().GetResponseAsync([new(ChatRole.User, note)], null, cancellationToken);
            }
            if (last.Role == ChatRole.Tool)
            {
                var note = messages.Last(m => m.Role == ChatRole.User).Text;
                if (!note.StartsWith(Input, StringComparison.Ordinal) ||
                    last.Contents.Single() is not FunctionResultContent { Result: string result })
                    return Reply("Assignment unavailable.");
                using var recipe = JsonDocument.Parse(result);
                if (!recipe.RootElement.GetProperty("skillId").ValueEquals("delegation-v1") ||
                    recipe.RootElement.GetProperty("tools").EnumerateArray().Single().GetProperty("name").GetString() != "delegate_task")
                    return Reply("Assignment unavailable.");
                return Call("call_tool", new()
                {
                    ["name"] = "delegate_task",
                    ["arguments"] = new
                    {
                        targetId = Target,
                        historyExchanges = 0,
                        brief = new
                        {
                            objective = "Number the supplied lines.",
                            relevantContext = note[Input.Length..],
                            priorDecisions = "None.",
                            constraints = "Local text only.",
                            expectedResult = "Numbered notes."
                        }
                    }
                });
            }
            if (last.Text.StartsWith(Input, StringComparison.Ordinal))
                return Call("load_skill", new() { ["skill_id"] = "delegation-v1" });
            using var receipt = JsonDocument.Parse(last.Text.Split('\n')[^1]);
            var delivery = receipt.RootElement;
            if (!delivery.GetProperty("kind").ValueEquals("Result")) throw new InvalidDataException();
            var outcome = delivery.GetProperty("outcome");
            return Reply(outcome.GetProperty("status").ValueEquals("Completed")
                ? outcome.GetProperty("text").GetString()! : "No completed outline.");
        }
    }

    // Historical reads need no runner or lease. Never accept a child ID from the browser.
    internal static async Task<IResult> Project(SqliteAgentStore store, Guid id, Binding binding, CancellationToken token)
    {
        while (true)
        {
            var state = await store.ReadTasksAsync(id, token);
            var root = await store.ReadAsync(id, token);
            if (root.Thread.AgentId != binding.Id || root.LinkedRootId != id || root.Handoffs != null ||
                state.Tree.Tasks.Length > 1) return Results.NotFound();
            var task = state.Tree.Tasks.SingleOrDefault();
            ThreadSnapshot? child = null;
            if (task is { Link: var link })
            {
                if (link.Mode != DelegationMode.Linked || link.RootThreadId != id || link.ParentThreadId != id ||
                    link.ParentTaskId != null || link.TargetId != Target || link.ChildThreadId == id ||
                    !task.SharedUserOrdinals.IsEmpty || task.ContinueParent) return Results.NotFound();
                child = await store.ReadAsync(link.ChildThreadId, token);
                if (child.LinkedRootId != id || child.Thread.AgentId != Target || child.Handoffs != null)
                    return Results.NotFound();
            }
            if ((await store.ReadTasksAsync(id, token)).Version != state.Version) continue;
            return Results.Ok(new PlanView(root, state, child, false, localOwner: binding.Display)
                .Project(!binding.Available, false, Conversations.Snapshot(root)));
        }
    }
}
