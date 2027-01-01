using System.Collections.Concurrent;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.Todo;

internal record ReviewRequest(string Snapshot, string? Message, Guid? TaskId = null,
    bool WakeOnQuestion = true, bool WakeOnResult = true)
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; init; }
}
internal record ReviewStep(string Owner, string Status, string? Request, string? Result,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool CompletionLimited = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ToolAdvice = null);

internal sealed class Reviews
{
    public const string Label = "Task review", Marker = "handoff:Lead", Lead = "Lead", Reviewer = "Reviewer";
    private readonly CompletionStops? _stops;
    public ReviewEdge? Edge { get; }
    private string Recipient => Edge?.Child ?? Reviewer;
    private string Display(string actor) => actor == Recipient ? Recipient : Edge?.Parent ?? Lead;
    private readonly SqliteAgentStore _store;
    private readonly AgentRunner _runner;
    private readonly AgentDefinition _lead;
    private readonly Func<Guid, bool> _allowed;
    private readonly Func<Guid, bool>? _archived;
    private bool Archived(Guid id) => _archived?.Invoke(id) == true;
    private readonly CancellationToken _stopping;

    private sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1);
        public Task Episode { get; set; } = Task.CompletedTask;
        public volatile bool Faulted;
        public string? Frozen;
        public readonly Guid Epoch = Guid.NewGuid();
    }

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public Reviews(SqliteAgentStore store, Func<Guid, bool> allowed, CancellationToken stopping,
        ReviewEdge? edge = null, AgentRegistry? named = null, CompletionStops? stops = null, Func<Guid, bool>? archived = null, RunTelemetryMiddleware? telemetry = null)
    {
        _store = store;
        _allowed = allowed;
        _archived = archived;
        _stopping = stopping;
        if (edge != null || named != null)
        {
            if (edge is not { Handoff: true } || named == null) throw new ArgumentException("Expected a configured handoff.");
            Edge = edge;
            _stops = stops;
            _lead = named.Get(edge.Marker).Definition;
            _runner = new(store, named, [new(edge.Marker, edge.Child, 0, 0)], maxSwitchesPerEpisode: 2);
            return;
        }
        var limits = new RunLimits(maxModelCalls: 1, maxToolCalls: 1, maxQueuedInputs: 1);
        var lead = new AgentDefinition(Lead, "Coordinate the task review.", new ReviewClient(false), limits: limits, middleware: new() { Telemetry = telemetry });
        var reviewer = new AgentDefinition(Reviewer, "Check assignment and return the report.", new ReviewClient(true), limits: limits, middleware: new() { Telemetry = telemetry });
        var registry = new AgentRegistry([new(lead, [Reviewer]), new(reviewer)]);
        _lead = registry.Get(Lead).Definition;
        _runner = new(store, registry, [new(Lead, Reviewer, 0, 0)], maxSwitchesPerEpisode: 2);
    }

    public ValueTask<AgentThread> Create(CancellationToken token) => _runner.CreateThreadAsync(_lead.Id, token);

    public async Task<ThreadSnapshot?> Read(Guid id, CancellationToken token)
    {
        if (!_allowed(id) && !Archived(id))
            return null;
        var state = await _store.ReadAsync(id, token);
        return state.LinkedRootId == null && state.Handoffs?.RootId is { } original &&
            (original == _lead.Id && _allowed(id) || original == Edge?.LegacyMarker && Archived(id)) &&
            (state.Thread.AgentId == original || state.Thread.AgentId == Recipient) ? state : null;
    }

    public async Task InspectStartup(Guid id)
    {
        if (await Read(id, _stopping) is { } state)
            _sessions[id] = new() { Frozen = Conversations.Snapshot(state) };
    }

    private Recovery? Decision(Session session, ThreadSnapshot state, string snapshot)
    {
        var actor = state.Thread.AgentId;
        if (state.Invocations.Any(Recovery.Unsafe))
            return Recovery.Held(Display(actor));
        if (actor == Recipient && state.Thread.ActiveRunId == null && state.Handoffs!.Pending == null)
            return new($"{Recipient} stopped without returning control. This turn cannot be replayed. Check the saved steps before starting a new review.");
        if (session.Frozen != snapshot || session.Faulted)
            return null;
        if (state.Thread.ActiveRunId is Guid active && state.Runs.LastOrDefault() is { Status: RunStatus.Running } run &&
            run.Id == active && state.Invocations.Where(c => c.RunId == active).All(c =>
                c.Call.Name == (actor == _lead.Id ? "transfer_to_agent" : "return_to_agent")))
            return Recovery.Claimed(Display(actor), run.ContinuationOf == null ? "Review" : actor == _lead.Id ? "Return" : "Handoff");
        if (state.Handoffs!.Pending is { } pending && pending.ToId == actor &&
            state.Thread.ActiveRunId == null && state.PendingInputs.IsEmpty)
            return new($"{Display(actor)} has an unclaimed {(pending.IsReturn ? "return" : "handoff")}. Resume only this reserved turn.", "resume");
        return null;
    }

    // Project only committed control transitions. Never serialize Run.Input (a
    // continuation carries a private brief), tool blocks, call IDs or raw replies.
    private ReviewStep[] Timeline(ThreadSnapshot state)
    {
        var changes = state.Handoffs!.Changes.ToDictionary(c => c.RunId);
        var calls = state.Invocations.Where(i => !(Edge?.Hybrid == true && ReviewStage.Auxiliary(i))).ToLookup(i => i.RunId);
        var messages = state.Messages.ToLookup(m => m.RunId);
        var steps = new List<ReviewStep>();
        string? request = null;
        Guid? previous = null;
        var phase = 0;
        foreach (var run in state.Runs)
        {
            if (run.ContinuationOf != previous)
                throw new InvalidDataException();
            var owner = phase == 1 ? Recipient : state.Handoffs.RootId;
            if (Edge != null && calls[run.Id].Any(i => phase switch
            {
                0 => i.Call.Name != (ReviewEdge.Consent(run) ? TodoTool.ToolName : "transfer_to_agent"),
                1 => i.Call.Name != "return_to_agent" && !WorkspaceProfile.Reader(i.Call.Name),
                _ => true
            })) throw new InvalidDataException();
            if (phase == 0)
            {
                var user = messages[run.Id].Single(m => m.Role == MessageRole.User);
                request = ((TextBlock)user.Content.Single()).Text;
            }
            var status = run.Status.ToString();
            string? result = null;
            previous = null;
            var initial = phase == 0;
            if (changes.TryGetValue(run.Id, out var change))
            {
                if (phase == 2 || run.Status != RunStatus.Completed || change.FromId != owner ||
                    change.ToId != (initial ? Recipient : state.Handoffs.RootId) || change.IsReturn == initial ||
                    !change.SharedUserOrdinals.IsEmpty || calls[run.Id].LastOrDefault() is not { } call ||
                    call.Status != InvocationStatus.Succeeded || call.Call.CallId != change.CallId ||
                    call.Call.Name != (initial ? "transfer_to_agent" : "return_to_agent"))
                    throw new InvalidDataException();
                status = initial ? $"Passed to {Recipient}" : $"Returned to {Display(state.Handoffs.RootId)}";
                previous = run.Id;
                phase++;
            }
            else if (phase == 2 && run.Status == RunStatus.Completed)
            {
                if ((Edge?.Hybrid == true ? messages[run.Id].Last() : messages[run.Id].Single()) is not { Role: MessageRole.Assistant, Content: [TextBlock text] } ||
                    Edge == null && text.Text != ReviewClient.Report(request!))
                    throw new InvalidDataException();
                result = text.Text;
                phase = 0;
            }
            else if (run.Status != RunStatus.Running)
            {
                if (Edge != null && initial && run.Status == RunStatus.Completed && !ReviewEdge.Consent(run))
                    status = "No transfer";
                phase = 0;
            }
            steps.Add(new(Display(owner), status, initial ? request : null, result, _stops?.Matches(run) == true, _stops?.ToolAdvice(run)));
        }
        if (previous != state.Handoffs.Pending?.RunId ||
            (state.Handoffs.Changes.LastOrDefault()?.ToId ?? state.Handoffs.RootId) != state.Thread.AgentId ||
            state.PendingInputs.Any(i => i.Kind != QueuedInputKind.FollowUp))
            throw new InvalidDataException();
        return [.. steps];
    }

    private string Phase(Session session, ThreadSnapshot state)
    {
        if (!session.Episode.IsCompleted)
            return "Working";
        if (session.Faulted || state.Thread.ActiveRunId != null || state.Handoffs!.Pending != null ||
            state.Thread.AgentId != _lead.Id ||
            Edge != null && state.Handoffs.Changes.Length == 2 && !ReviewEdge.Reported(state) ||
            state.Invocations.Any(i => i.Status is InvocationStatus.Pending or InvocationStatus.Executing or InvocationStatus.Uncertain))
            return "Blocked";
        return state.PendingInputs.IsEmpty ? "Ready" : "Paused";
    }

    private bool CanQueue(ThreadSnapshot state) =>
        state.Thread.AgentId == _lead.Id && state.Thread.ActiveRunId is Guid active &&
        state.Runs.LastOrDefault() is { ContinuationOf: null } run && run.Id == active && state.PendingInputs.IsEmpty;

    public async Task<IResult> Handle(Guid id, string action, ReviewRequest? request, CancellationToken token)
    {
        var archived = Archived(id);
        if (archived ? request != null : !_allowed(id))
            return Results.NotFound();
        var session = _sessions.GetOrAdd(id, _ => new());
        await session.Gate.WaitAsync(token);
        try
        {
            if (await Read(id, token) is not { } state)
                return Results.NotFound();
            var steps = Timeline(state);
            var current = Conversations.Snapshot(state);
            var snapshot = $"{session.Epoch:N}-{current}";
            var phase = archived ? "Blocked" : Phase(session, state);
            var recovery = archived ? new Recovery(ReviewEdge.ReadOnly) : phase == "Blocked" ? Decision(session, state, current) : null;
            var canQueue = phase == "Working" && CanQueue(state) && (Edge == null || state.Handoffs!.Changes.IsEmpty);
            if (Edge != null)
            {
                var initial = state.Handoffs!.Changes.IsEmpty;
                var save = phase == "Ready" && ReviewEdge.Reported(state) && !state.Runs.Any(ReviewEdge.Consent);
                if (archived ? !Archived(id) : !_allowed(id)) return Results.NotFound();
                if (request == null)
                    return Results.Ok(new
                    {
                        snapshot,
                        phase,
                        canQueue,
                        steps,
                        recovery,
                        owner = Display(state.Thread.AgentId),
                        handoffLead = Edge.Parent,
                        reviewer = Recipient,
                        queued = state.PendingInputs.SingleOrDefault()?.Text,
                        canStart = initial && phase == "Ready",
                        canSave = save,
                        checklist = TodoTool.Read(state)
                    });
                if (request.Extra != null) return Results.BadRequest();
                if (action is "prompt" or "follow-up")
                {
                    var text = request.Message?.Trim();
                    if (text is not { Length: > 0 and <= 500 }) return Results.BadRequest();
                    if (text.StartsWith("[plan]", StringComparison.Ordinal)
                        ? !save || action != "prompt" || !text.StartsWith("[plan] ", StringComparison.Ordinal)
                        : !initial)
                        return Results.Conflict();
                    request = request with { Message = text };
                }
            }
            if (request == null)
                return Results.Ok(new
                {
                    snapshot,
                    phase,
                    canQueue,
                    owner = state.Thread.AgentId,
                    steps,
                    recovery,
                    queued = state.PendingInputs.SingleOrDefault()?.Text
                });
            token.ThrowIfCancellationRequested();
            if (snapshot != request.Snapshot || request.TaskId != null || !_allowed(id))
                return Results.Conflict();
            if (action is "prompt" or "follow-up" && (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 4000))
                return Results.BadRequest();
            var observed = new QueueCondition(state.Thread, state.PendingInputs);
            switch (action)
            {
                case "interrupt" when recovery?.Action == action:
                    await _store.RecoverInterruptedRunAsync(id, state.Thread.ActiveRunId!.Value, state.Thread.Revision, token);
                    return Results.NoContent();
                case "follow-up" when canQueue:
                    await _store.EnqueueAsync(id, _lead.Id, QueuedInputKind.FollowUp, request.Message!, null, _lead.Limits, observed, token);
                    return Results.NoContent();
                case "clear" when phase == "Paused":
                    await _store.ClearQueueAsync(id, observed, token);
                    return Results.NoContent();
                case "resume" when recovery?.Action == action:
                case "prompt" when phase == "Ready":
                case "drain" when phase == "Paused":
                    var episode = action == "resume" ? _runner.ResumeHandoffAsync(id, state.Handoffs!.Pending!.RunId, _stopping, token)
                        : action == "prompt" ? _runner.StreamAsync(_lead, id, request.Message!, _stopping, token)
                        : _runner.DrainAsync(_lead, id, _stopping, token);
                    var stream = episode.GetAsyncEnumerator();
                    var admitted = false;
                    try
                    {
                        if (!await stream.MoveNextAsync() || stream.Current is not RunStarted)
                            return Results.Conflict();
                        admitted = true;
                        session.Episode = Consume(session, stream);
                        return Results.StatusCode(StatusCodes.Status202Accepted);
                    }
                    finally
                    {
                        if (!admitted)
                            await stream.DisposeAsync();
                    }
                default:
                    return Results.Conflict();
            }
        }
        catch (InvalidOperationException) { return Results.Conflict(); }
        finally { session.Gate.Release(); }
    }

    private async Task Consume(Session session, IAsyncEnumerator<AgentEvent> stream)
    {
        try
        {
            await using (stream)
                while (await stream.MoveNextAsync())
                {
                    // Follow reserved ownership changes only. Advancing past a
                    // plain reply could claim a queued replacement without Drain.
                    if (Edge != null && stream.Current is RunEnded { Result.Handoff: null })
                        break;
                }
        }
        catch (Exception) { session.Faulted = true; }
    }

    public Task Stop() => Task.WhenAll(_sessions.Values.Select(s => s.Episode));
}
