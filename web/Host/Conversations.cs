using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Tools.Todo;
using AgentFletch.Storage.Sqlite;

internal record DraftDecision(Guid Run, string Digest, string Action);
internal record SnapshotRequest(string Snapshot);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal record CreateRequest(string AgentId, string? ModelId = null, Guid? ProviderRevision = null);
internal record Summary(Guid Id, string AgentId, string Title, DateTimeOffset Updated, string? Status, string Kind = "chat", ModelOption? Model = null, bool Archived = false, string? PlannerRecovery = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Display { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reader { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadSample { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; init; }
    internal string Binding => Model == null ? AgentId : $"{AgentId}/{Model.Id}";
}

internal sealed class Conversations(SqliteAgentStore store, Models models, string directory, CancellationToken stopping)
{
    private readonly Dictionary<ReviewEdge, Plans> _named = models.ReviewsByRoute.Where(pair => !pair.Key.Handoff).ToDictionary(
        pair => pair.Key, pair => new Plans(store, directory, id => CatalogAgent(directory, id) == pair.Key.Marker,
            stopping, edge: pair.Key, namedRegistry: pair.Value, stops: models.Stops,
            archived: id => pair.Key.Hybrid && CatalogAgent(directory, id) == pair.Key.LegacyMarker));

    private readonly Reviews? _handoff = models.ReviewsByRoute.Keys.SingleOrDefault(e => e.Handoff) is { } route
        ? new(store, id => CatalogAgent(directory, id) == route.Marker, stopping, route, models.ReviewsByRoute[route], models.Stops,
            id => route.Hybrid && CatalogAgent(directory, id) == route.LegacyMarker) : null;

    public Reviews ReviewPanel(Guid id) => _handoff != null && _handoff.Edge!.Recognizes(CatalogAgent(directory, id))
        ? _handoff : Coordinator;

    public async Task<IResult> LinkedPanel(Guid id, string action, ReviewRequest? request, CancellationToken token)
    {
        if (CatalogAgent(directory, id) is { } key && models.Bindings.TryGetValue(key, out var binding) && binding.LocalLink)
        {
            if (request == null) return await OwnerLink.Project(store, id, binding, token);
            if (!binding.Available) return Results.Conflict();
            return await binding.Panel!.Handle(id, action, request, token);
        }
        return await Panel(id, false).Handle(id, action, request, token);
    }

    public Plans Panel(Guid id, bool detached)
    {
        var marker = CatalogAgent(directory, id);
        return _named.FirstOrDefault(pair => pair.Key.Detached == detached && pair.Key.Recognizes(marker)).Value
            ?? (detached ? Background : Planner);
    }

    public async Task StartWorkers(CancellationToken token)
    {
        await Background.StartWorker(token);
        foreach (var (edge, panel) in _named)
            if (edge.Detached) await panel.StartWorker(token);
    }

    public Plans Background { get; } = new(store, directory, id => CatalogAgent(directory, id) == Plans.BackgroundMarker, stopping, detached: true, telemetry: models.LocalTelemetry);
    public Plans Planner { get; } = new(store, directory, id => CatalogAgent(directory, id) == Plans.Marker, stopping, telemetry: models.LocalTelemetry);
    public Reviews Coordinator { get; } = new(store, id => CatalogAgent(directory, id) == Reviews.Marker, stopping, telemetry: models.LocalTelemetry);
    private readonly ConcurrentDictionary<Guid, PiDispatcher> _attached = new();

    // Populated once under the process lock before listening. Disconnects never
    // turn a run admitted by this host into a recovery candidate.
    private readonly Dictionary<Guid, string> _atStartup = new();

    private IEnumerable<Guid> Catalog()
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.thread"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id))
                yield return id;
    }

    public async Task InspectStartupAsync(OwnerDefinitions? definitions)
    {
        foreach (var id in Catalog())
        {
            var marker = CatalogAgent(directory, id);
            if (_named.FirstOrDefault(pair => pair.Key.Marker == marker).Value is { } named)
            {
                await named.InspectStartup(id);
                continue;
            }
            if (_handoff != null && marker == _handoff.Edge!.Marker)
            {
                await _handoff.InspectStartup(id);
                continue;
            }
            if (definitions != null && marker != null && !models.Bindings.ContainsKey(marker))
                await definitions.IncludeHistory(marker);
            models.IncludeHistory(marker);
            switch (marker)
            {
                case Plans.Marker: await Planner.InspectStartup(id); continue;
                case Plans.BackgroundMarker: await Background.InspectStartup(id); continue;
                case Reviews.Marker: await Coordinator.InspectStartup(id); continue;
            }
            if (await Authorized(id, CancellationToken.None) is { } state &&
                state.Thread.ActiveRunId is Guid active && state.Runs.LastOrDefault() is { Status: RunStatus.Running } run &&
                run.Id == active)
                _atStartup[id] = Snapshot(state);
        }
    }

    // Only threads created by this host have a private catalog entry. A UUID alone grants nothing.
    private string Marker(Guid id) => Path.Combine(directory, $"{id:D}.thread");

    internal static string? CatalogAgent(string directory, Guid id)
    {
        try
        {
            var marker = new FileInfo(Path.Combine(directory, $"{id:D}.thread"));
            if (!marker.Exists || marker.LinkTarget != null || marker.Length > 128)
                return null;
            return File.ReadAllText(marker.FullName);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // The ordinary agent binding is immutable. Recheck the private marker
    // on every command and output record, including already-open sockets.
    private readonly ConcurrentDictionary<Guid, CloudPlanner> _cloud = new();
    private readonly ConcurrentDictionary<Guid, CancellationToken> _planning = new();
    private bool Archived(Guid id, string binding) => models.Bindings.TryGetValue(binding, out var custom) && custom.DefinitionId.HasValue
        ? !custom.Available || custom.Destination != null && models.Session?.Allows(id) != true
        : binding is DraftPlanner.Label or CloudPlanner.Label
        ? !_planning.TryGetValue(id, out var session) || session.IsCancellationRequested
        : SessionProvider.Managed(binding) ? models.Session?.Allows(id) != true
        : models.Notes is { } notes && binding == notes.Label && !notes.Grant.Active(id);
    public bool StillAuthorized(Summary thread) => CatalogAgent(directory, thread.Id) == thread.Binding && !Archived(thread.Id, thread.Binding);

    private async Task<ThreadSnapshot?> Authorized(Guid id, CancellationToken token)
    {
        var agent = CatalogAgent(directory, id);
        if (agent == null || !models.Bindings.ContainsKey(agent))
            return null;
        var state = await store.ReadAsync(id, token);
        if (state.Thread.AgentId != agent || state.LinkedRootId != null || state.Handoffs != null)
            return null;
        bool known = agent switch
        {
            _ when models.Bindings[agent].Scope is { } scope => OwnerExport.Known(state, scope),
            _ when models.Workspace?.HasBinding(agent) == true => WorkspaceProfile.Known(state),
            _ when models.Notes?.Label == agent => WorkspaceEditor.Known(state),
            SkillAuthor.Label or SkillProposal.Label => SkillAuthor.Known(state),
            DraftPlanner.Label or CloudPlanner.Label => DraftPlanner.Known(state, !_planning.ContainsKey(id)),
            Researcher.Label => Researcher.Known(state),
            DirectoryProfile.Binding => DirectoryProfile.Known(state),
            ChecklistClient.Agent or Models.ListBinding or Models.PersonalBinding => state.Invocations.All(i => i.Call.Name == TodoTool.ToolName) &&
                state.Messages.SelectMany(m => m.Content).All(b => b is TextBlock or
                    ToolCallBlock { Name: TodoTool.ToolName } or ToolResultBlock { Name: TodoTool.ToolName }),
            _ => state.Invocations.IsEmpty && state.Messages.All(m => m.Role != MessageRole.Tool &&
                m.Content.All(block => block is TextBlock))
        };
        return known ? state : null;
    }

    public async Task<Summary?> Find(Guid id, CancellationToken token)
    {
        if (CatalogAgent(directory, id) is { } key && models.Bindings.TryGetValue(key, out var saved) && saved.LocalLink)
        {
            var root = await store.ReadAsync(id, token);
            if (root.LinkedRootId != id || root.Thread.AgentId != key || root.Handoffs != null) return null;
            return new(id, key, saved.Display!, root.Messages.LastOrDefault()?.CreatedUtc ?? File.GetLastWriteTimeUtc(Marker(id)),
                root.Runs.LastOrDefault()?.Status.ToString(), "linked", Archived: !saved.Available)
            { Display = saved.Display };
        }
        foreach (var (edge, panel) in _named)
        {
            if (await panel.Read(id, token) is not { } named) continue;
            var label = edge.Label;
            return new(id, label, named.Runs.FirstOrDefault()?.Input.Split('\n')[0] ?? label,
                named.Messages.LastOrDefault()?.CreatedUtc ?? File.GetLastWriteTimeUtc(Marker(id)),
                named.Runs.LastOrDefault()?.Status.ToString(), edge.Detached ? "detached" : "linked");
        }
        if (await Background.Read(id, token) is { } background)
            return new(id, Plans.BackgroundLabel, Plans.BackgroundLabel, background.Messages.LastOrDefault()?.CreatedUtc ??
                File.GetLastWriteTimeUtc(Marker(id)), background.Runs.LastOrDefault()?.Status.ToString(), "detached");
        if (await Planner.Read(id, token) is { } plan)
            return new(id, Plans.Label, Plans.Label, plan.Messages.LastOrDefault()?.CreatedUtc ??
                File.GetLastWriteTimeUtc(Marker(id)), plan.Runs.LastOrDefault()?.Status.ToString(), "linked");
        var reviews = ReviewPanel(id);
        if (await reviews.Read(id, token) is { } review)
        {
            var label = reviews.Edge?.Label ?? Reviews.Label;
            return new(id, label, reviews == Coordinator ? label : review.Runs.FirstOrDefault()?.Input.Split('\n')[0] ?? label,
                review.Messages.LastOrDefault()?.CreatedUtc ?? File.GetLastWriteTimeUtc(Marker(id)),
                review.Runs.LastOrDefault()?.Status.ToString(), "handoff");
        }
        if (await Authorized(id, token) is not { } state)
            return null;
        var binding = models.Bindings[state.Thread.AgentId];
        var first = state.Messages.FirstOrDefault(m => m.Role == MessageRole.User)?
            .Content.OfType<TextBlock>().FirstOrDefault()?.Text;
        var status = binding.ReadSample && _atStartup.ContainsKey(id)
            ? "Interrupted" : state.Runs.LastOrDefault()?.Status.ToString();
        var title = binding.ReadSample ? "README check · " + status
            : binding.Scope?.Alias != null ? OwnerExport.FileTitle(state)
            : binding.Agent == ChecklistClient.Agent
            ? first?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault() ?? "Checklist"
            : first?.Split('\n')[0] ?? "New chat";
        if (title.Length > 70)
            title = title[..(char.IsHighSurrogate(title[69]) ? 69 : 70)] + "…";
        var recovery = binding.Id is DraftPlanner.Label or CloudPlanner.Label && state.Thread.ActiveRunId != null &&
            _atStartup.TryGetValue(id, out var startup) && startup == Snapshot(state) ? startup : null;
        return new(id, binding.Agent, title, state.Messages.LastOrDefault()?.CreatedUtc ?? File.GetLastWriteTimeUtc(Marker(id)),
            status, Model: binding.Model, Archived: Archived(id, binding.Id), PlannerRecovery: recovery)
        { ReadSample = binding.ReadSample, Display = binding.Display, Reader = binding.Scope != null, Destination = binding.Destination };
    }

    public async Task<IResult> List(CancellationToken token)
    {
        var threads = new List<Summary>();
        foreach (var id in Catalog())
            if (await Find(id, token) is { } summary)
                threads.Add(summary);
        return Results.Ok(threads.OrderByDescending(t => t.Updated));
    }

    public async Task<IResult> Create(CreateRequest request, CancellationToken session, CancellationToken token)
    {
        if (request.AgentId == null) return Results.BadRequest();
        var custom = models.Bindings.TryGetValue(request.AgentId, out var definition) && definition.DefinitionId.HasValue;
        if (custom && !definition!.Available) return Results.Conflict(new { code = "revision_conflict" });
        if (!custom && !models.Agents.Contains(request.AgentId))
            return Results.BadRequest();
        var target = request.AgentId;
        if (models.Workspace?.HasAgent(target) == true || target is Models.Assistant or Models.Editor or DirectoryProfile.Agent or Models.CloudList or Models.Personal)
        {
            target += "/" + request.ModelId;
            if (!models.Bindings.TryGetValue(target, out var selected))
                return Results.BadRequest();
            if (selected.Dispatcher == null)
                return Results.Conflict();
        }
        else if (request.ModelId != null)
            return Results.BadRequest();
        if (SessionProvider.Managed(target) && models.Session?.CanBind(request.ProviderRevision, session, request.ModelId) != true)
            return Results.Conflict();
        if (!SessionProvider.Managed(target) && request.ProviderRevision.HasValue) return Results.BadRequest();
        if (custom)
        {
            try
            {
                var created = definition!.LocalLink ? await definition.Panel!.Create(token)
                    : await store.CreateThreadAsync(target, token);
                if (definition!.Destination != null &&
                    (!definition.Available || models.Session?.Bind(created.Id, definition.ProviderRevision, session) != true))
                    return Results.Conflict();
                return await Publish(created.Id, target, token);
            }
            catch (InvalidOperationException)
            {
                if (await store.ReadAgentAsync(target, token) is not { } row ||
                    (await store.CurrentAgentAsync(row.Id, token))?.Binding == target) throw;
                return Results.Conflict(new { code = "revision_conflict" });
            }
        }
        var (thread, binding) = request.AgentId switch
        {
            _ when _handoff != null && _handoff.Edge!.Label == target => (await _handoff.Create(token), _handoff.Edge.Marker),
            _ when _named.Keys.SingleOrDefault(edge => edge.Label == target) is { } route =>
                (await _named[route].Create(token), route.Marker),
            Plans.BackgroundLabel => (await Background.Create(token), Plans.BackgroundMarker),
            Plans.Label => (await Planner.Create(token), Plans.Marker),
            Reviews.Label => (await Coordinator.Create(token), Reviews.Marker),
            _ => (await store.CreateThreadAsync(target, token), target)
        };
        if (SessionProvider.Managed(binding) && models.Session?.Bind(thread.Id, request.ProviderRevision, session, request.ModelId) != true)
            return Results.Conflict();
        if (models.Notes is { } notes && binding == notes.Label) notes.Grant.Bind(thread.Id);
        if (binding is DraftPlanner.Label or CloudPlanner.Label)
        {
            session.ThrowIfCancellationRequested();
            var cloud = binding == CloudPlanner.Label ? new CloudPlanner() : null;
            _attached[thread.Id] = await DraftPlanner.Bind(store, models, directory, thread.Id, session, cloud);
            if (cloud != null) _cloud[thread.Id] = cloud;
            _planning[thread.Id] = session;
        }
        return await Publish(thread.Id, binding, token);
    }

    internal async Task<IResult> Publish(Guid id, string binding, CancellationToken token)
    {
        var path = Marker(id);
        await File.WriteAllTextAsync(path + ".tmp", binding, token);
        File.Move(path + ".tmp", path);
        return Results.Ok(await Find(id, token));
    }

    // Queue edits need not advance the run revision. Bind resume to both.
    internal static string Snapshot(ThreadSnapshot state) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new QueueCondition(state.Thread, state.PendingInputs))));

    public async Task<IResult> Queue(Guid id, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state || Archived(id, state.Thread.AgentId))
            return Results.NotFound();
        var snapshot = Snapshot(state);
        var inspecting = models.Workspace?.HasBinding(state.Thread.AgentId) == true;
        var latest = state.Runs.LastOrDefault();
        var recent = inspecting ? state.Invocations.Where(i => i.Status == InvocationStatus.Succeeded)
            .TakeLast(4).ToArray() : null;
        return Results.Ok(new
        {
            snapshot,
            canClarify = CloudPlanner.CanClarify(state),
            plannerReceipt = state.Thread.AgentId == CloudPlanner.Label ? CloudPlanner.Receipt(state) : null,
            workspaceReceipts = recent?.Select(i => i.Call.Name),
            workspaceOutcomes = recent?.Select(WorkspaceProfile.Outcome),
            checklist = inspecting || state.Thread.AgentId is ChecklistClient.Agent or Models.ListBinding or Models.PersonalBinding ? TodoTool.Read(state) : null,
            directoryUsage = inspecting || state.Thread.AgentId is DirectoryProfile.Binding or Models.ListBinding or Models.PersonalBinding ? DirectoryUsage.Summary(directory, state) : null,
            runId = latest?.Id,
            status = latest?.Status.ToString(),
            completionLimited = models.Stops.Matches(latest),
            toolAdvice = models.Stops.ToolAdvice(latest),
            needsRecovery = _atStartup.GetValueOrDefault(id) == snapshot,
            steering = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.Steering).Select(i => i.Text),
            followUp = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.FollowUp).Select(i => i.Text)
        });
    }

    public async Task<IResult> Recover(Guid id, SnapshotRequest request, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state) return Results.NotFound();
        // Retiring a planner chat removes dispatch authority. Only the interrupted
        // startup run may be settled here, without creating a new planner session.
        if (state.Thread.AgentId is not (DraftPlanner.Label or CloudPlanner.Label))
        {
            if (Archived(id, state.Thread.AgentId)) return Results.NotFound();
            if (models.Bindings[state.Thread.AgentId].Dispatcher == null) return Results.Conflict();
        }
        if (state.Thread.ActiveRunId is not Guid runId || request.Snapshot != Snapshot(state) ||
            request.Snapshot != _atStartup.GetValueOrDefault(id))
            return Results.Conflict();

        // Pi denies mutation of a foreign lease. The store also requires the same
        // active run and revision and exclusive access to its OS lease file.
        try
        {
            await store.RecoverInterruptedRunAsync(id, runId, state.Thread.Revision, token);
            return Results.NoContent();
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict();
        }
    }

    public async Task<IResult> Drain(Guid id, SnapshotRequest request, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state || Archived(id, state.Thread.AgentId))
            return Results.NotFound();
        if (request.Snapshot != Snapshot(state))
            return Results.Conflict();
        if (Dispatcher(id, state.Thread.AgentId) is not { } available)
            return Results.Conflict();
        var dispatcher = _attached.GetOrAdd(id, available);
        return await dispatcher.TryDrainAsync(id, new(state.Thread, state.PendingInputs), token)
            ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Conflict();
    }

    private readonly SemaphoreSlim _draftReview = new(1, 1);

    private static bool Fresh(ThreadSnapshot state) => state.Runs.Length == 1 && state.Thread.ActiveRunId == null &&
        state.PendingInputs.IsEmpty && state.Invocations.IsEmpty;

    public Task<IResult> ScheduleReview(Guid id, DraftDecision? decision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(_cloud.TryGetValue(id, out var planner) && !Archived(id, CloudPlanner.Label) &&
            CatalogAgent(directory, id) == CloudPlanner.Label ? planner.Review(decision) : Results.NotFound());
    }

    public async Task<IResult> FileReview(Guid id, DraftDecision? decision, CancellationToken token)
    {
        if (models.Notes is not { } notes || await Authorized(id, token) is not { } state ||
            state.Thread.AgentId != notes.Label) return Results.NotFound();
        return await notes.Review(state, decision, token);
    }

    public async Task<IResult> DecideDraft(Guid id, DraftDecision request, CancellationToken token)
    {
        if (await Authorized(id, token) is not { Thread.AgentId: SkillProposal.Label } state)
            return Results.NotFound();
        if (!Fresh(state) || request.Action is not ("approve" or "reject") ||
            SkillProposal.Read(state) is not { } proposal || proposal.Run != request.Run || proposal.Digest != request.Digest)
            return Results.Conflict();
        var approve = request.Action == "approve";
        token.ThrowIfCancellationRequested();
        if (CatalogAgent(directory, id) != SkillProposal.Label || !proposal.Claim.Decide(directory, id, approve))
            return Results.Conflict();
        if (approve)
        {
            // The socket definition never has a writer. Only this request receives
            // the ephemeral capability, fenced again inside the native tool gate.
            try
            {
                var writer = SkillAuthor.Profile(store, directory, proposal, id);
                await new AgentRunner(store).RunAsync(writer, id, proposal.Command, token);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Results.Conflict();
            }
        }
        return await ReviewDraft(id, token);
    }

    public async Task<IResult> ReviewDraft(Guid id, CancellationToken token)
    {
        if (await Authorized(id, token) is not { Thread.AgentId: SkillAuthor.Label or SkillProposal.Label } state)
            return Results.NotFound();
        SkillProposal? proposal = null;
        if (state.Thread.AgentId == SkillProposal.Label)
        {
            proposal = SkillProposal.Read(state);
            if (proposal == null) return SkillProposal.Refusal(state);
            var decision = proposal.Claim.Decision(directory, id);
            if (decision == "pending" && Fresh(state))
                return Results.Ok(new { status = "pending", proposal.Run, proposal.Content, proposal.Digest });
            if (decision != "approved")
                return Results.Ok(new { status = decision == "pending" ? "stale" : decision });
        }
        if (SkillAuthor.ConfirmedRun(state, proposal) is not Guid run)
            return SkillAuthor.Proposed(state) ?? Results.Ok(new { status = "unconfirmed" });
        if (!await _draftReview.WaitAsync(0, token)) return Results.Conflict();
        try
        {
            var result = await SkillAuthor.Review(directory, run, token, proposal);
            if (await Authorized(id, token) is not { } current || SkillAuthor.ConfirmedRun(current, proposal) != run ||
                CatalogAgent(directory, id) != state.Thread.AgentId || SkillProposal.Read(current) != proposal ||
                proposal != null && proposal.Claim.Decision(directory, id) != "approved") return Results.NotFound();
            return result;
        }
        finally { _draftReview.Release(); }
    }

    // Without a credential there is no execution session or socket.
    public async Task<IResult> History(Guid id, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state ||
            (Dispatcher(id, state.Thread.AgentId) != null && !Archived(id, state.Thread.AgentId)) || CatalogAgent(directory, id) != state.Thread.AgentId)
            return Results.NotFound();
        return Results.Ok(state.Messages.Where(m => m.Role != MessageRole.Tool && m.Content.All(b => b is TextBlock))
            .Select(m => new
            {
                role = m.Role == MessageRole.User ? "user" : "assistant",
                content = m.Content.Cast<TextBlock>().Select(block => new { type = "text", text = block.Text })
            }));
    }

    private PiDispatcher? Dispatcher(Guid id, string binding) =>
        binding is DraftPlanner.Label or CloudPlanner.Label ? _attached.GetValueOrDefault(id) : models.Bindings[binding].Dispatcher;

    public Task<PiConnection> Attach(Summary thread, Binding selected, CancellationToken token) =>
        _attached.GetOrAdd(thread.Id, selected.Dispatcher ?? Dispatcher(thread.Id, thread.Binding)!)
            .AttachAsync(thread.Id, allowNewSession: false, token);

    public Task Stop() => Task.WhenAll(_attached.Select(entry => entry.Value.StopSessionAsync(entry.Key)).Append(Coordinator.Stop()).Append(_handoff?.Stop() ?? Task.CompletedTask).Append(Planner.Stop()).Append(Background.Stop()).Concat(_named.Values.Select(panel => panel.Stop()))
        .Concat(models.Bindings.Values.Where(b => b.Panel != null).Select(b => b.Panel!.Stop())));
}
