using System.Collections.Concurrent;
using AgentFletch;
using AgentFletch.Storage.Sqlite;

internal sealed class Plans
{
    public const string Label = "Workshop planner", Marker = "linked:Planner", Parent = "Planner", Child = "Supplies";
    public const string BackgroundLabel = "Background workshop", BackgroundMarker = "detached:Organizer", Organizer = "Organizer";
    private readonly string _directory;
    private AgentRunner Inspection => _background?.Inspection ?? _runner;
    private readonly BackgroundWork? _background;
    private readonly SqliteAgentStore _store;
    private readonly Func<Guid, bool> _allowed;
    private readonly Func<Guid, bool>? _archived;
    private bool Archived(Guid id) => _archived?.Invoke(id) == true;
    private readonly CancellationToken _stopping;
    private readonly AgentRunner _runner;
    private readonly AgentDefinition _parent;
    private readonly ReviewEdge? _edge;
    private readonly CompletionStops? _stops;

    private sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1);
        public List<Task> Streams { get; } = [];
        public (Guid Run, CancellationTokenSource Stop)? Message { get; set; }
        public Guid Epoch = Guid.NewGuid();
        public string? Frozen;
        public bool Blocked { get; set; }
        public bool Held { get; set; }
    }

    // Archived and live actions share one gate, including worker enrollment.
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    private readonly bool _local;
    internal Plans(SqliteAgentStore store, string directory, Func<Guid, bool> allowed, CancellationToken stopping,
        AgentRunner runner, AgentDefinition parent)
    {
        _local = true;
        _store = store;
        _directory = directory;
        _allowed = allowed;
        _stopping = stopping;
        _runner = runner;
        _parent = parent;
    }

    public Plans(SqliteAgentStore store, string directory, Func<Guid, bool> allowed, CancellationToken stopping, bool detached = false,
        ReviewEdge? edge = null, AgentRegistry? namedRegistry = null, CompletionStops? stops = null, Func<Guid, bool>? archived = null, RunTelemetryMiddleware? telemetry = null)
    {
        _directory = directory;
        _store = store;
        _allowed = allowed;
        _archived = archived;
        _stopping = stopping;
        if (edge != null)
        {
            _edge = edge;
            _stops = stops;
            _parent = namedRegistry!.Get(edge.Marker).Definition;
            if (edge.Detached) _background = new BackgroundWork(store, namedRegistry, edge.Marker, edge.Child);
            _runner = _background?.Runner ?? AgentRunner.CreateLinked(store, namedRegistry, [new(edge.Marker, edge.Child)], new(1, 1, 1, 1));
            return;
        }
        var limits = new RunLimits(maxModelCalls: 1, maxToolCalls: 1, maxQueuedInputs: 1, maxQueuedRuns: 1);
        var name = detached ? Organizer : Parent;
        var planner = new AgentDefinition(name, "Reserve two spare packs. Check-in opens at 9 am.", new PlannerClient(false, detached), limits: limits, middleware: new() { Telemetry = telemetry });
        var supplies = new AgentDefinition(Child, "Ask your parent for the reserve.", new PlannerClient(true), limits: limits, middleware: new() { Telemetry = telemetry });
        var registry = new AgentRegistry([new(planner, [Child]), new(supplies)]);
        _parent = registry.Get(name).Definition;
        _background = detached ? new BackgroundWork(store, registry) : null;
        _runner = _background?.Runner ?? AgentRunner.CreateLinked(store, registry, [new(Parent, Child)], new(1, 1, 1, 1));
    }

    public ValueTask StartWorker(CancellationToken token) => _background!.Start(token);

    public async Task<AgentThread> Create(CancellationToken token)
    {
        if (_background is { Running: false })
            throw new InvalidOperationException("Worker unavailable.");
        var thread = await _runner.CreateThreadAsync(_parent.Id, token);
        _sessions[thread.Id] = new();
        return thread;
    }

    public async Task<ThreadSnapshot?> Read(Guid id, CancellationToken token)
    {
        if (!_allowed(id) && !Archived(id))
            return null;
        var root = await _store.ReadAsync(id, token);
        return root.LinkedRootId == id && root.Handoffs == null && (root.Thread.AgentId == _parent.Id && _allowed(id) ||
            root.Thread.AgentId == _edge?.LegacyMarker && Archived(id))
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
                    link.Mode != (_background == null ? DelegationMode.Linked : DelegationMode.Detached) || link.ChildThreadId == id || link.TargetId != (_edge?.Child ?? Child))
                    return null;
                child = await _store.ReadAsync(link.ChildThreadId, token);
                if (child.LinkedRootId != id || child.Thread.AgentId != link.TargetId || child.Handoffs != null)
                    return null;
            }
            if ((await _store.ReadTasksAsync(id, token)).Version == state.Version)
                return (_allowed(id) || Archived(id)) ? new(root, state, child, _background != null, _edge, _stops) : null;
        }
    }

    public async Task InspectStartup(Guid id)
    {
        if (await View(id, _stopping) is not { } saved)
            return;
        await Inspection.AttachTaskRootAsync(id, _stopping);
        _sessions[id] = new() { Frozen = _background != null || _edge == null || saved.RequiresReview ? saved.Snapshot : null };
    }

    private async Task<IResult> Archive(Session session, Guid id, PlanView view, string snapshot,
        string action, ReviewRequest? request, CancellationToken token)
    {
        var holds = await Inspection.InspectTaskEffectHoldsAsync(id, token);
        var decision = session.Frozen == view.Snapshot && !session.Blocked ? view.Decision(holds) :
            new Recovery("Workshop changed outside this session. Stop the host and inspect the journal.");
        // Validate receipts and actor bindings on POST too.
        var projection = view.Project(true, !holds.IsEmpty, snapshot, decision);
        if (!_allowed(id))
            return Results.NotFound();
        if (request == null)
            return Results.Ok(projection);
        if (request.Snapshot != snapshot || request.TaskId != view.TaskId || action != decision.Action)
            return Results.Conflict();
        if (action == "interrupt")
        {
            var observed = await Inspection.InspectTaskRunAsync(id, view.Abandoned!.Thread.Id, token);
            if (!view.Matches(observed) || !_allowed(id))
                return Results.Conflict();
            var operation = Recovery.Record(_directory, observed);
            token.ThrowIfCancellationRequested();
            if (!_allowed(id))
                return Results.Conflict();
            await Inspection.RecoverTaskRunAsync(observed, operation, _stopping);
            // Each interruption changes the tree version, even for the other actor.
            session.Frozen = (await View(id, _stopping))?.Snapshot ?? "unavailable";
            return Results.NoContent();
        }

        token.ThrowIfCancellationRequested();
        // Attachment can immediately wake the worker. Never return to the
        // archive on a lost acknowledgement or an uncertain admission.
        session.Frozen = null;
        session.Epoch = Guid.NewGuid();
        try
        {
            if (_background != null)
                await _runner.AttachTaskRootAsync(id, _stopping);
            else
                await Dispatch(session, id);
            return Results.Accepted();
        }
        catch
        {
            session.Blocked = true;
            throw;
        }
    }

    public async Task<IResult> Handle(Guid id, string action, ReviewRequest? request, CancellationToken token)
    {
        if (Archived(id))
        {
            if (request != null || await View(id, token) is not { } past || !Archived(id)) return Results.NotFound();
            return Results.Ok(past.Project(true, false, past.Snapshot, new Recovery(ReviewEdge.ReadOnly)));
        }
        if (!_allowed(id))
            return Results.NotFound();
        if (!_sessions.TryGetValue(id, out var session))
            return Results.NotFound();
        await session.Gate.WaitAsync(token);
        try
        {
            if (_local)
            {
                if (request is not { Extra: null, TaskId: null, WakeOnQuestion: true, WakeOnResult: true } ||
                    action != "wait" || request.Message?.Trim() is not { Length: > 0 and <= 400 } note ||
                    session.Blocked || await Read(id, token) is not { } root || !root.Runs.IsEmpty ||
                    request.Snapshot != Conversations.Snapshot(root) || !_allowed(id)) return Results.Conflict();
                return await Start(session, id, _runner.StreamAsync(_parent, id, OwnerLink.Input + note, _stopping, token));
            }
            if (await View(id, token) is not { } view)
                return Results.NotFound();
            session.Blocked |= _background is { Running: false };
            var snapshot = $"{session.Epoch:N}-{view.Snapshot}";
            if (_edge != null && request?.Extra != null) return Results.BadRequest();
            if (session.Frozen != null)
                return await Archive(session, id, view, snapshot, action, request, token);
            if ((_background != null || _edge != null) && !session.Held)
                session.Held = !(await _runner.InspectTaskEffectHoldsAsync(id, token)).IsEmpty;
            session.Blocked |= session.Held;
            if (request == null || _edge != null)
            {
                var projection = view.Project(session.Blocked, session.Held, snapshot);
                if (request == null) return _allowed(id) ? Results.Ok(projection) : Results.NotFound();
            }
            if (session.Blocked || view.Interrupted || request.Snapshot != snapshot || !_allowed(id))
                return Results.Conflict();
            token.ThrowIfCancellationRequested();
            var text = request.Message?.Trim();
            if (_edge != null)
            {
                if (action == (_edge.Detached ? "detach" : "wait") && view.Empty && request.TaskId == null &&
                    text is { Length: > 0 and <= 500 } && !text.StartsWith("[plan]", StringComparison.Ordinal))
                {
                    if (_background != null)
                        await _runner.SetWakeAsync(id, new(request.WakeOnResult, request.WakeOnQuestion), token);
                    return await Start(session, id, _runner.StreamAsync(_parent, id, text, _stopping, token));
                }
                if (action == "note" && request.TaskId == null && text is { Length: > 0 and <= 500 })
                {
                    if (text.StartsWith("[plan]", StringComparison.Ordinal)
                        ? !view.CanSave || !text.StartsWith("[plan] ", StringComparison.Ordinal)
                        : !_edge.Detached || !view.CanNote)
                        return Results.Conflict();
                    return await Start(session, id, _runner.StreamAsync(_parent, id, text, _stopping, token),
                        message: _edge.Detached);
                }
                if (action != "cancel" && (!_edge.Detached || action is not ("abort" or "drain" or "question" or "result")))
                    return Results.Conflict();
            }
            switch (action)
            {
                case "wait" or "continue" when view.Empty && _background == null:
                case "detach" when view.Empty && _background != null:
                    if (!int.TryParse(text, out var count) || count is < 1 or > 999)
                        return Results.BadRequest();
                    if (_background != null)
                        await _runner.SetWakeAsync(id, new(request.WakeOnResult, request.WakeOnQuestion), token);
                    return await Start(session, id, _runner.StreamAsync(_parent, id,
                        PlannerClient.Assignment(count, action == "continue", _background != null), _stopping, token));
                case "question" or "result" when _background != null && request.TaskId == view.TaskId &&
                    view.Notice is { } notice && action == view.WakeAction:
                    return await _runner.RequestWakeAsync(id, notice.DeliveryId, token)
                        ? Results.Accepted() : Results.Conflict();
                case "note" when view.CanNote:
                case "follow-up" when view.CanQueue:
                    if (string.IsNullOrEmpty(text) || text.Length > 500)
                        return Results.BadRequest();
                    if (action == "note")
                        return await Start(session, id, _runner.StreamAsync(_parent, id, PlannerClient.Note + text, _stopping, token),
                            message: _background != null);
                    // Only a fresh note can accept a follow-up. No successor
                    // can start while this gate is held and the queue is empty.
                    await _runner.EnqueueAsync(_parent, id, QueuedInputKind.FollowUp,
                        PlannerClient.Follow + text, cancellationToken: token);
                    return Results.NoContent();
                case "cancel" when view.CanCancel && request.TaskId == view.TaskId:
                    if (_background != null)
                        return await _runner.CancelDetachedAsync(id, view.TaskId!.Value, token)
                            ? Results.Accepted() : Results.Conflict();
                    if (!await _runner.CancelLinkedAsync(id, view.TaskId!.Value, token))
                        return Results.Conflict();
                    await Dispatch(session, id);
                    return Results.Accepted();
                case "abort" when view.CanAbort:
                    if (_background != null)
                    {
                        // A worker wake can claim the parent outside our gate.
                        // Only signal the exact human turn, never its successor.
                        if (session.Message is not { } active || active.Run != view.Active || active.Stop.IsCancellationRequested)
                            return Results.Conflict();
                        active.Stop.Cancel();
                        return Results.Accepted();
                    }
                    return await _runner.AbortLinkedAsync(id, token) ? Results.Accepted() : Results.Conflict();
                case "drain" when view.CanDrain:
                    return await Start(session, id, _runner.DrainAsync(_parent, id, _stopping, token), true);
                case "clear" when view.CanDrain && view.Queued != null:
                    await _runner.ClearQueueAsync(id, token);
                    // A crash may have left a settled note awaiting its next
                    // queue claim. Only unpaused parents become eligible here.
                    await Dispatch(session, id);
                    return Results.NoContent();
                default:
                    return Results.Conflict();
            }
        }
        catch (InvalidOperationException) { return Results.Conflict(); }
        finally { session.Gate.Release(); }
    }

    private async Task<IResult> Start(Session session, Guid id, IAsyncEnumerable<AgentEvent> events, bool drain = false, bool message = false)
    {
        if (await Admit(session, id, events, message))
            return Results.Accepted();
        if (!drain)
            return Results.Conflict();
        // An empty drain can unpause a waiting result without starting a run.
        await Dispatch(session, id);
        return Results.NoContent();
    }

    private async Task<bool> Admit(Session session, Guid id, IAsyncEnumerable<AgentEvent> events, bool message = false)
    {
        var stop = message ? new CancellationTokenSource() : null;
        var stream = events.GetAsyncEnumerator(stop?.Token ?? default);
        var admitted = false;
        try
        {
            if (!await stream.MoveNextAsync())
                return false;
            if (stream.Current is not RunStarted started)
                throw new InvalidDataException();
            if (stop != null)
                session.Message = (started.RunId, stop);
            admitted = true;
            session.Streams.RemoveAll(t => t.IsCompleted);
            session.Streams.Add(Consume(session, id, stream, stop));
            return true;
        }
        finally
        {
            if (!admitted)
            {
                stop?.Dispose();
                await stream.DisposeAsync();
            }
        }
    }

    // Admission is serialized, execution is independent across parent and child.
    // Only the runner selects eligible heads. No browser-supplied delivery IDs.
    private async Task Dispatch(Session session, Guid id)
    {
        if (_background != null || session.Blocked || _stopping.IsCancellationRequested || !_allowed(id))
            return;
        var tree = await _runner.ReadLinkedAsync(id, _stopping);
        foreach (var item in tree.Eligible)
        {
            if (!_allowed(id))
                return;
            await Admit(session, id, _runner.DeliverAsync(id, item.DeliveryId, _stopping));
        }
    }

    private async Task Consume(Session session, Guid id, IAsyncEnumerator<AgentEvent> stream, CancellationTokenSource? stop)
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
            if (stop != null)
            {
                if (session.Message?.Stop == stop)
                    session.Message = null;
                stop.Dispose();
            }
            session.Blocked |= fault;
            await Dispatch(session, id);
        }
        catch (Exception) { session.Blocked = true; }
        finally { session.Gate.Release(); }
    }

    public async Task Stop()
    {
        if (_background != null)
            await _background.Stop();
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
