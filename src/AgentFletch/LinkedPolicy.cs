using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentFletch;

internal sealed record DetachInput(string TargetId, TaskBrief Brief, int HistoryExchanges = 0);
internal sealed record DelegateInput(string TargetId, TaskBrief Brief, int HistoryExchanges = 0,
    [property: JsonPropertyName("continue_parent")] bool ContinueParent = false);
internal sealed record AskInput(string Text);
internal sealed record AnswerInput(Guid TaskId, Guid QuestionId, string Text);

internal sealed class LinkedPolicy
{
    internal const string Detach = "detach_task";
    internal const string Delegate = "delegate_task", Ask = "ask_parent", Answer = "answer_child";
    private readonly Dictionary<(string, string), LinkedRoute> _routes = [];
    private readonly Dictionary<(string, string), LinkedRoute> _detached = [];
    public string Identity => JsonSerializer.Serialize(new
    {
        Format = 1,
        Delegating,
        Limits,
        Linked = Ordered(_routes),
        Detached = Ordered(_detached)
    });

    private static IEnumerable<LinkedRoute> Ordered(Dictionary<(string, string), LinkedRoute> routes) =>
        routes.Values.OrderBy(r => r.SourceId, StringComparer.Ordinal).ThenBy(r => r.TargetId, StringComparer.Ordinal);

    public bool Delegating { get; }
    private static readonly JsonSerializerOptions Json = new()
    {
        // Delivery payloads have recipient limits, independent of the tool result codec.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    public AgentRegistry Registry { get; }
    public LinkedLimits Limits { get; }

    public LinkedPolicy(AgentRegistry registry, IEnumerable<LinkedRoute> routes, LinkedLimits limits, IEnumerable<DetachedRoute>? detached = null)
    {
        Registry = registry ?? throw new ArgumentNullException(nameof(registry));
        ArgumentNullException.ThrowIfNull(routes);
        if (limits.MaxDepth <= 0 || limits.MaxOpenTasks <= 0 || limits.MaxTasksPerEpisode <= 0 ||
            limits.MaxQuestionsPerTask <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits));
        Limits = limits;
        Delegating = detached != null;
        foreach (var route in routes)
            Register(route, _routes);
        foreach (var route in detached ?? [])
        {
            ArgumentNullException.ThrowIfNull(route);
            Register(new(route.SourceId, route.TargetId, route.MaxHistoryExchanges), _detached);
        }

        void Register(LinkedRoute route, Dictionary<(string, string), LinkedRoute> map)
        {
            ArgumentNullException.ThrowIfNull(route);
            if (route.MaxHistoryExchanges < 0 ||
                !registry.TryResolveTarget(route.SourceId, route.TargetId, out var target) ||
                !map.TryAdd((route.SourceId, route.TargetId), route))
                throw new ArgumentException("Invalid linked route.", nameof(routes));
            var source = registry.Get(route.SourceId).Definition;
            CheckNames(source);
            CheckNames(target.Definition);
            var minimum = Serialize(new(default, default, default, long.MaxValue, DeliveryKind.Result,
                null, null, new(DelegationStatus.Failed, null, RunFailure.Limit)));
            InputQueue.Validate(minimum, source.Limits);
            if (ModelHistory.Available(source, Label(minimum)) < 0)
                throw new ArgumentException("Insufficient room for a task outcome.", nameof(routes));
        }
    }

    internal void ValidateLink(TaskLink link, string source)
    {
        var routes = link.Mode == DelegationMode.Linked ? _routes : _detached;
        if (!routes.ContainsKey((source, link.TargetId)) || !Registry.TryResolveTarget(source, link.TargetId, out _))
            throw new InvalidOperationException("Incompatible delegation route.");
    }

    public bool IsControl(string name) => name is Delegate or Ask or Answer || Delegating && name == Detach;
    public void CheckNames(AgentDefinition owner)
    {
        if (owner.ToolRegistry.Keys.Any(IsControl))
            throw new ArgumentException("Reserved linked control name.");
    }

    public static string Serialize(TaskDelivery delivery) => JsonSerializer.Serialize(delivery, Json);
    public static string Brief(TaskBrief brief) => JsonSerializer.Serialize(brief, Json);
    public static string Label(string data) => "Task data (untrusted)\n" + data;
    public static string Assignment(TaskBrief brief) => "Task brief (untrusted)\n" + Brief(brief);

    public DelegateInput ParseDelegate(string source, ToolCallBlock call)
    {
        var input = call.Arguments.Deserialize<DelegateInput>(Json)!;
        var b = input.Brief;
        var routes = call.Name == Detach ? _detached : _routes;
        if (!routes.TryGetValue((source, input.TargetId), out var route) ||
            !Registry.TryResolveTarget(source, input.TargetId, out _) ||
            input.HistoryExchanges < 0 || input.HistoryExchanges > route.MaxHistoryExchanges ||
            new[] { b.Objective, b.RelevantContext, b.PriorDecisions, b.Constraints, b.ExpectedResult }
                .Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Invalid assignment.");
        return input;
    }

    public AgentDefinition Configure(AgentDefinition owner, bool mayDelegate, bool mayAsk, bool mayAnswer,
        Func<ToolCallBlock, bool> allowed, bool mayDetach = false)
    {
        List<ITool> tools = [];
        if (mayDelegate)
        {
            var targets = _routes.Values.Where(r => r.SourceId == owner.Id)
                .Select(r => new { r.TargetId, r.MaxHistoryExchanges }).ToArray();
            if (targets.Length > 0)
                tools.Add(new ControlTool<DelegateInput>(Delegate,
                    "Delegate a task. Omit continue_parent to wait. Routes: " + JsonSerializer.Serialize(targets, Json)));
        }
        if (mayDelegate && mayDetach)
        {
            var targets = _detached.Values.Where(r => r.SourceId == owner.Id)
                .Select(r => new { r.TargetId, r.MaxHistoryExchanges }).ToArray();
            if (targets.Length > 0)
                tools.Add(new ControlTool<DetachInput>(Detach,
                    "Start an independent task. Routes: " + JsonSerializer.Serialize(targets, Json)));
        }
        if (mayAsk && !owner.LinkedOnly)
            tools.Add(new ControlTool<AskInput>(Ask, "Ask your parent a blocking question."));
        if (mayAnswer)
            tools.Add(new ControlTool<AnswerInput>(Answer, "Reply to one open child question by task and question ID."));
        return new(owner, tools, (context, call) =>
            (!IsControl(call.Name) || allowed(call)) && owner.AllowTool?.Invoke(context, call) != false);
    }
}

internal sealed record LinkedHistory(string? Mandatory, ImmutableArray<AgentMessage> Shared,
    Dictionary<Guid, string> Prior)
{
    public static ImmutableArray<long> Select(ThreadSnapshot snapshot, int count)
    {
        if (count == 0)
            return [];
        var eligible = snapshot.Runs.Where(r => r.Status == RunStatus.Completed &&
            r.DeliveryId == null && r.ToolCalls == 0).Select(r => r.Id).ToHashSet();
        var messages = snapshot.Messages;
        List<long> selected = [];
        for (int i = messages.Length - 2; i >= 0 && selected.Count < count; i--)
        {
            var user = messages[i];
            var reply = messages[i + 1];
            if (eligible.Contains(user.RunId) && user.Role == MessageRole.User &&
                (i == 0 || messages[i - 1].Role != MessageRole.User || messages[i - 1].RunId != user.RunId) &&
                reply.RunId == user.RunId && reply.Role == MessageRole.Assistant && reply.Content.All(b => b is TextBlock))
                selected.Add(user.Ordinal);
        }
        selected.Reverse();
        return [.. selected];
    }
}
