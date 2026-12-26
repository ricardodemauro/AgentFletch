using System.Text.Json;

namespace AgentFletch;

// Trusted host configuration. No application callbacks run inside a storage transaction.
internal sealed class HandoffPolicy
{
    private readonly Dictionary<(string, string), HandoffRoute> _routes = [];
    private readonly int _depth;
    public int Switches { get; }
    public AgentRegistry Registry { get; }

    public HandoffPolicy(AgentRegistry registry, IEnumerable<HandoffRoute> routes, int depth, int switches)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(switches);
        Registry = registry;
        Switches = switches;
        _depth = depth;
        foreach (var route in routes)
        {
            ArgumentNullException.ThrowIfNull(route);
            if (route.SourceId == route.TargetId || route.MaxHistoryExchanges < 0 ||
                route.DefaultHistoryExchanges < 0 || !registry.TryResolveTarget(route.SourceId, route.TargetId, out var target) ||
                !_routes.TryAdd((route.SourceId, route.TargetId), route))
                throw new ArgumentException("Invalid handoff route.", nameof(routes));
            CheckNames(registry.Get(route.SourceId).Definition);
            CheckNames(target.Definition);
        }
    }

    private static void CheckNames(AgentDefinition agent)
    {
        if (agent.ToolRegistry.Keys.Any(IsControl))
            throw new ArgumentException("Reserved handoff tool name.");
    }

    public static bool IsControl(string name) => name is HandoffInput.Push or HandoffInput.Pop;

    public HandoffHistory Validate(ThreadSnapshot snapshot, AgentDefinition owner)
    {
        CheckNames(owner);
        if (Registry.Get(snapshot.Thread.AgentId).Definition != owner)
            throw new InvalidOperationException("Expected registered owner.");
        var history = new HandoffHistory(snapshot);
        if (history.Path.Count - 1 > _depth)
            throw new InvalidOperationException("Depth exceeds configured limit.");
        foreach (var frame in history.Path)
        {
            if (frame.Entry is not { } entry)
                continue;
            var route = Route(entry.FromId, entry.ToId);
            if (entry.SharedUserOrdinals.Length > route.MaxHistoryExchanges ||
                history.Inputs[entry.RunId].Count > route.MaxHistoryExchanges)
                throw new InvalidOperationException("History grant revoked.");
        }
        if (snapshot.Handoffs!.Pending is { IsReturn: true } pop)
            Route(pop.ToId, pop.FromId);
        return history;
    }

    private HandoffRoute Route(string source, string target) =>
        _routes.TryGetValue((source, target), out var route) && Registry.TryResolveTarget(source, target, out _)
            ? route : throw new InvalidOperationException("Missing route.");

    private IEnumerable<ITool> Controls(string[] path, int switches)
    {
        if (switches <= 0)
            yield break;
        if (path.Length > 1)
            yield return new HandoffTool<ReturnArguments>(HandoffInput.Pop, "Return to the previous owner with a complete brief.");
        if (path.Length > _depth)
            yield break;
        var targets = _routes.Values.Where(r => r.SourceId == path[^1] && !path.Contains(r.TargetId))
            .Select(r => new { r.TargetId, r.MaxHistoryExchanges, DefaultHistoryExchanges = Math.Min(r.MaxHistoryExchanges, r.DefaultHistoryExchanges) })
            .ToArray();
        if (targets.Length > 0)
            yield return new HandoffTool<TransferArguments>(HandoffInput.Push,
                "Transfer with a complete brief. Eligible routes: " + JsonSerializer.Serialize(targets, ToolDescriptor.Json));
    }

    public AgentDefinition Configure(AgentDefinition owner, HandoffHistory history, int switches,
        int queued, Action<HandoffChange> stage)
    {
        var path = history.Path.Select(f => f.Agent).ToArray();
        var effective = new AgentDefinition(owner, Controls(path, switches), (context, call) =>
        {
            if (IsControl(call.Name))
            {
                var input = HandoffInput.Read(call);
                var returning = input.Target == null;
                var target = input.Target ?? path[^2];
                int count = 0;
                if (!returning)
                {
                    var route = Route(owner.Id, target);
                    count = input.Count ?? Math.Min(route.MaxHistoryExchanges, route.DefaultHistoryExchanges);
                    if (count > route.MaxHistoryExchanges || path.Contains(target))
                        return false;
                }
                var destination = Registry.Get(target).Definition;
                var next = new AgentDefinition(destination,
                    Controls(returning ? path[..^1] : [.. path, target], switches - 1), (_, _) => false);
                CheckInput(next, input.Text, returning);
                stage(new(context.RunId, call.CallId, owner.Id, target, returning, history.Active.Latest(count),
                    switches - 1, Math.Min(queued, destination.Limits.MaxQueuedRuns)));
            }
            return owner.AllowTool?.Invoke(context, call) != false;
        });
        if (history.PendingInput is { } pending)
            CheckInput(effective, pending.Text, pending.Target == null);
        return effective;
    }

    private static void CheckInput(AgentDefinition agent, string input, bool returning)
    {
        InputQueue.Validate(input, agent.Limits);
        if (ModelHistory.Available(agent, ModelHistory.Label(input, returning)) < 0)
            throw new InvalidOperationException("Handoff context exceeds recipient limit.");
    }
}
