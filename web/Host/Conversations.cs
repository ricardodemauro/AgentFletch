using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

internal record SnapshotRequest(string Snapshot);
internal record CreateRequest(string AgentId);
internal record Summary(Guid Id, string AgentId, string Title, DateTimeOffset Updated, string? Status, string Kind = "chat");

internal sealed class Conversations(SqliteAgentStore store, string directory, CancellationToken stopping)
{
    public static readonly string[] Agents = ["Outline", "Echo", Reviews.Label, Plans.Label, Plans.BackgroundLabel];
    public Plans Background { get; } = new(store, directory, id => CatalogAgent(directory, id) == Plans.BackgroundMarker, stopping, detached: true);
    public Plans Planner { get; } = new(store, directory, id => CatalogAgent(directory, id) == Plans.Marker, stopping);
    public Reviews Coordinator { get; } = new(store, id => CatalogAgent(directory, id) == Reviews.Marker, stopping);
    private readonly Dictionary<string, PiDispatcher> _dispatchers = new[] { "Outline", "Echo" }.ToDictionary(id => id,
        id => new PiDispatcher(store, new AgentDefinition(id, "", id == "Echo" ? new EchoClient() : new OutlineClient()),
            new PiModel("local", "mock", id)));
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

    public async Task InspectStartupAsync()
    {
        foreach (var id in Catalog())
        {
            switch (CatalogAgent(directory, id))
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

    private static string? CatalogAgent(string directory, Guid id)
    {
        try
        {
            var marker = new FileInfo(Path.Combine(directory, $"{id:D}.thread"));
            if (!marker.Exists || marker.LinkTarget != null || marker.Length > 32)
                return null;
            return File.ReadAllText(marker.FullName);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // The ordinary agent binding is immutable. Recheck the private marker
    // on every command and output record, including already-open sockets.
    public bool StillAuthorized(Summary thread) => CatalogAgent(directory, thread.Id) == thread.AgentId;

    private async Task<ThreadSnapshot?> Authorized(Guid id, CancellationToken token)
    {
        var agent = CatalogAgent(directory, id);
        if (agent == null || !_dispatchers.ContainsKey(agent))
            return null;
        var state = await store.ReadAsync(id, token);
        if (state.Thread.AgentId != agent || state.LinkedRootId != null || state.Handoffs != null ||
            !state.Invocations.IsEmpty || state.Messages.Any(m => m.Role == MessageRole.Tool ||
                m.Content.Any(block => block is not TextBlock)))
            return null;
        return state;
    }

    public async Task<Summary?> Find(Guid id, CancellationToken token)
    {
        if (await Background.Read(id, token) is { } background)
            return new(id, Plans.BackgroundLabel, Plans.BackgroundLabel, background.Messages.LastOrDefault()?.CreatedUtc ??
                File.GetLastWriteTimeUtc(Marker(id)), background.Runs.LastOrDefault()?.Status.ToString(), "detached");
        if (await Planner.Read(id, token) is { } plan)
            return new(id, Plans.Label, Plans.Label, plan.Messages.LastOrDefault()?.CreatedUtc ??
                File.GetLastWriteTimeUtc(Marker(id)), plan.Runs.LastOrDefault()?.Status.ToString(), "linked");
        if (await Coordinator.Read(id, token) is { } review)
            return new(id, Reviews.Label, Reviews.Label, review.Messages.LastOrDefault()?.CreatedUtc ??
                File.GetLastWriteTimeUtc(Marker(id)), review.Runs.LastOrDefault()?.Status.ToString(), "handoff");
        if (await Authorized(id, token) is not { } state)
            return null;
        var agent = state.Thread.AgentId;
        var title = state.Messages.FirstOrDefault(m => m.Role == MessageRole.User)?
            .Content.OfType<TextBlock>().FirstOrDefault()?.Text.Split('\n')[0] ?? "New chat";
        if (title.Length > 70)
            title = title[..(char.IsHighSurrogate(title[69]) ? 69 : 70)] + "…";
        return new(id, agent, title, state.Messages.LastOrDefault()?.CreatedUtc ?? File.GetLastWriteTimeUtc(Marker(id)),
            state.Runs.LastOrDefault()?.Status.ToString());
    }

    public async Task<IResult> List(CancellationToken token)
    {
        var threads = new List<Summary>();
        foreach (var id in Catalog())
            if (await Find(id, token) is { } summary)
                threads.Add(summary);
        return Results.Ok(threads.OrderByDescending(t => t.Updated));
    }

    public async Task<IResult> Create(CreateRequest request, CancellationToken token)
    {
        if (!Agents.Contains(request.AgentId))
            return Results.BadRequest();
        var (thread, binding) = request.AgentId switch
        {
            Plans.BackgroundLabel => (await Background.Create(token), Plans.BackgroundMarker),
            Plans.Label => (await Planner.Create(token), Plans.Marker),
            Reviews.Label => (await Coordinator.Create(token), Reviews.Marker),
            _ => (await store.CreateThreadAsync(request.AgentId, token), request.AgentId)
        };
        var path = Marker(thread.Id);
        await File.WriteAllTextAsync(path + ".tmp", binding, token);
        File.Move(path + ".tmp", path);
        return Results.Ok(await Find(thread.Id, token));
    }

    // Queue edits need not advance the run revision. Bind resume to both.
    internal static string Snapshot(ThreadSnapshot state) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new QueueCondition(state.Thread, state.PendingInputs))));

    public async Task<IResult> Queue(Guid id, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state)
            return Results.NotFound();
        var snapshot = Snapshot(state);
        var latest = state.Runs.LastOrDefault();
        return Results.Ok(new
        {
            snapshot,
            runId = latest?.Id,
            status = latest?.Status.ToString(),
            needsRecovery = _atStartup.GetValueOrDefault(id) == snapshot,
            steering = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.Steering).Select(i => i.Text),
            followUp = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.FollowUp).Select(i => i.Text)
        });
    }

    public async Task<IResult> Recover(Guid id, SnapshotRequest request, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state)
            return Results.NotFound();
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
        if (await Authorized(id, token) is not { } state)
            return Results.NotFound();
        if (request.Snapshot != Snapshot(state))
            return Results.Conflict();
        var dispatcher = _attached.GetOrAdd(id, _dispatchers[state.Thread.AgentId]);
        return await dispatcher.TryDrainAsync(id, new(state.Thread, state.PendingInputs), token)
            ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Conflict();
    }

    public Task<PiConnection> Attach(Summary thread, CancellationToken token) =>
        _attached.GetOrAdd(thread.Id, _dispatchers[thread.AgentId])
            .AttachAsync(thread.Id, allowNewSession: false, token);

    public Task Stop() => Task.WhenAll(_attached.Select(entry => entry.Value.StopSessionAsync(entry.Key)).Append(Coordinator.Stop()).Append(Planner.Stop()).Append(Background.Stop()));
}
