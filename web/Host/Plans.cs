using System.Collections.Concurrent;
using AgentFletch;
using AgentFletch.Storage.Sqlite;

internal sealed class Plans
{
    public const string Label = "Workshop planner", Marker = "linked:Planner", Parent = "Planner", Child = "Supplies";
    private readonly SqliteAgentStore _store;
    private readonly Func<Guid, bool> _allowed;
    private readonly CancellationToken _stopping;
    private readonly AgentRunner _runner;
    private readonly AgentDefinition _parent;

    private sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1);
        public List<Task> Streams { get; } = [];
        public bool Blocked { get; set; }
    }

    // A session exists only for roots created by this process. On restart we
    // can inspect the durable projection without attaching or replaying it.
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public Plans(SqliteAgentStore store, Func<Guid, bool> allowed, CancellationToken stopping)
    {
        _store = store;
        _allowed = allowed;
        _stopping = stopping;
        var limits = new RunLimits(maxModelCalls: 1, maxToolCalls: 1, maxQueuedInputs: 1, maxQueuedRuns: 1);
        var planner = new AgentDefinition(Parent, "Reserve two spare packs.", new PlannerClient(false), limits: limits);
        var supplies = new AgentDefinition(Child, "Ask Planner for the reserve.", new PlannerClient(true), limits: limits);
        var registry = new AgentRegistry([new(planner, [Child]), new(supplies)]);
        _parent = registry.Get(Parent).Definition;
        _runner = AgentRunner.CreateLinked(store, registry, [new(Parent, Child)], new(1, 1, 1, 1));
    }

    public async Task<AgentThread> Create(CancellationToken token)
    {
        var thread = await _runner.CreateThreadAsync(Parent, token);
        _sessions[thread.Id] = new();
        return thread;
    }

    public async Task<ThreadSnapshot?> Read(Guid id, CancellationToken token)
    {
        if (!_allowed(id))
            return null;
        var root = await _store.ReadAsync(id, token);
        return root.LinkedRootId == id && root.Handoffs == null && root.Thread.AgentId == Parent && _allowed(id)
            ? root : null;
    }

    // Bracket reads of the two thread journals with the version of the task
    // tree. The child address always comes from the authorized durable link.
    private async Task<PlanView?> View(Guid id, CancellationToken token)
    {
        if (await Read(id, token) == null)
            return null;
        while (true)
        {
            var state = await _store.ReadTasksAsync(id, token);
            var root = await Read(id, token);
            if (root == null || state.Tree.Tasks.Length > 1)
                return null;
            var link = state.Tree.Tasks.SingleOrDefault()?.Link;
            ThreadSnapshot? child = null;
            if (link != null)
            {
                if (link.RootThreadId != id || link.ParentThreadId != id || link.ParentTaskId != null ||
                    link.Mode != DelegationMode.Linked || link.ChildThreadId == id || link.TargetId != Child)
                    return null;
                child = await _store.ReadAsync(link.ChildThreadId, token);
                if (child.LinkedRootId != id || child.Thread.AgentId != Child || child.Handoffs != null)
                    return null;
            }
            if ((await _store.ReadTasksAsync(id, token)).Version == state.Version)
                return _allowed(id) ? new(root, state, child) : null;
        }
    }

    public async Task<IResult> Handle(Guid id, string action, ReviewRequest? request, CancellationToken token)
    {
        if (!_allowed(id))
            return Results.NotFound();
        if (!_sessions.TryGetValue(id, out var session))
            return await View(id, token) is not { } saved ? Results.NotFound() :
                request == null ? Results.Ok(saved.Project(true)) : Results.Conflict();

        await session.Gate.WaitAsync(token);
        try
        {
            if (await View(id, token) is not { } view)
                return Results.NotFound();
            if (request == null)
                return Results.Ok(view.Project(session.Blocked));
            if (session.Blocked || view.Interrupted || request.Snapshot != view.Snapshot || !_allowed(id))
                return Results.Conflict();
            token.ThrowIfCancellationRequested();
            var text = request.Message?.Trim();
            switch (action)
            {
                case "wait" or "continue" when view.Empty:
                    if (!int.TryParse(text, out var count) || count is < 1 or > 999)
                        return Results.BadRequest();
                    return await Start(session, id, _runner.StreamAsync(_parent, id,
                        PlannerClient.Assignment(count, action == "continue"), _stopping, token));
                case "note" when view.CanNote:
                case "follow-up" when view.CanQueue:
                    if (string.IsNullOrEmpty(text) || text.Length > 500)
                        return Results.BadRequest();
                    if (action == "note")
                        return await Start(session, id, _runner.StreamAsync(_parent, id, PlannerClient.Note + text, _stopping, token));
                    // Only a fresh note can accept a follow-up. No successor
                    // can start while this gate is held and the queue is empty.
                    await _runner.EnqueueAsync(_parent, id, QueuedInputKind.FollowUp,
                        PlannerClient.Follow + text, cancellationToken: token);
                    return Results.NoContent();
                case "cancel" when view.CanCancel && request.TaskId == view.TaskId:
                    if (!await _runner.CancelLinkedAsync(id, view.TaskId!.Value, token))
                        return Results.Conflict();
                    await Dispatch(session, id);
                    return Results.Accepted();
                case "abort" when view.CanAbort:
                    return await _runner.AbortLinkedAsync(id, token) ? Results.Accepted() : Results.Conflict();
                case "drain" when view.CanDrain:
                    return await Start(session, id, _runner.DrainAsync(_parent, id, _stopping, token), true);
                case "clear" when view.CanDrain && view.Queued != null:
                    await _runner.ClearQueueAsync(id, token);
                    return Results.NoContent();
                default:
                    return Results.Conflict();
            }
        }
        catch (InvalidOperationException) { return Results.Conflict(); }
        finally { session.Gate.Release(); }
    }

    private async Task<IResult> Start(Session session, Guid id, IAsyncEnumerable<AgentEvent> events, bool drain = false)
    {
        if (await Admit(session, id, events))
            return Results.Accepted();
        if (!drain)
            return Results.Conflict();
        // An empty drain can unpause a waiting result without starting a run.
        await Dispatch(session, id);
        return Results.NoContent();
    }

    private async Task<bool> Admit(Session session, Guid id, IAsyncEnumerable<AgentEvent> events)
    {
        var stream = events.GetAsyncEnumerator();
        var admitted = false;
        try
        {
            if (!await stream.MoveNextAsync())
                return false;
            if (stream.Current is not RunStarted)
                throw new InvalidDataException();
            admitted = true;
            session.Streams.RemoveAll(t => t.IsCompleted);
            session.Streams.Add(Consume(session, id, stream));
            return true;
        }
        finally
        {
            if (!admitted)
                await stream.DisposeAsync();
        }
    }

    // Admission is serialized, execution is independent across parent and child.
    // Only the runner selects eligible heads. No browser-supplied delivery IDs.
    private async Task Dispatch(Session session, Guid id)
    {
        if (session.Blocked || _stopping.IsCancellationRequested || !_allowed(id))
            return;
        var tree = await _runner.ReadLinkedAsync(id, _stopping);
        foreach (var item in tree.Eligible)
        {
            if (!_allowed(id))
                return;
            await Admit(session, id, _runner.DeliverAsync(id, item.DeliveryId, _stopping));
        }
    }

    private async Task Consume(Session session, Guid id, IAsyncEnumerator<AgentEvent> stream)
    {
        var fault = false;
        try
        {
            await using (stream)
            {
                while (await stream.MoveNextAsync())
                {
                    if (stream.Current is not RunEnded)
                        continue;
                    // The event after RunEnded may claim a queued note.
                    // Serialize that claim with snapshot checks and abort.
                    await session.Gate.WaitAsync();
                    try
                    {
                        if (!_allowed(id) || session.Blocked)
                        {
                            session.Blocked = true;
                            break;
                        }
                        if (!await stream.MoveNextAsync())
                            break;
                        if (stream.Current is not RunStarted)
                            throw new InvalidDataException();
                    }
                    finally { session.Gate.Release(); }
                }
            }
        }
        catch (Exception) { fault = true; }

        await session.Gate.WaitAsync();
        try
        {
            session.Blocked |= fault;
            await Dispatch(session, id);
        }
        catch (Exception) { session.Blocked = true; }
        finally { session.Gate.Release(); }
    }

    public async Task Stop()
    {
        foreach (var session in _sessions.Values)
        {
            await session.Gate.WaitAsync();
            Task[] tasks;
            try { tasks = [.. session.Streams]; }
            finally { session.Gate.Release(); }
            await Task.WhenAll(tasks);
        }
    }
}
