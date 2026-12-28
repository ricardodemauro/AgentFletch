using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

internal record DrainRequest(string Snapshot);
internal record CreateRequest(string AgentId);
internal record Summary(Guid Id, string AgentId, string Title, DateTimeOffset Updated, string? Status);

internal sealed class Conversations(SqliteAgentStore store, string directory)
{
    public static readonly string[] Agents = ["Outline", "Echo"];
    private readonly Dictionary<string, PiDispatcher> _dispatchers = Agents.ToDictionary(id => id,
        id => new PiDispatcher(store, new AgentDefinition(id, "", id == "Echo" ? new EchoClient() : new OutlineClient()),
            new PiModel("local", "mock", id)));
    private readonly ConcurrentDictionary<Guid, PiDispatcher> _attached = new();

    // Only threads created by this host have a private catalog entry. A UUID alone grants nothing.
    private string Marker(Guid id) => Path.Combine(directory, $"{id:D}.thread");

    private async Task<ThreadSnapshot?> Authorized(Guid id, CancellationToken token)
    {
        var marker = new FileInfo(Marker(id));
        if (!marker.Exists || marker.LinkTarget != null || marker.Length > 32)
            return null;
        var agent = await File.ReadAllTextAsync(marker.FullName, token);
        if (!_dispatchers.ContainsKey(agent))
            return null;
        var state = await store.ReadAsync(id, token);
        if (state.Thread.AgentId != agent || state.LinkedRootId != null || state.Handoffs != null)
            return null;
        return state;
    }

    public async Task<Summary?> Find(Guid id, CancellationToken token)
    {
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
        foreach (var path in Directory.EnumerateFiles(directory, "*.thread"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)
                && await Find(id, token) is { } summary)
                threads.Add(summary);
        return Results.Ok(threads.OrderByDescending(t => t.Updated));
    }

    public async Task<IResult> Create(CreateRequest request, CancellationToken token)
    {
        if (!Agents.Contains(request.AgentId))
            return Results.BadRequest();
        var thread = await store.CreateThreadAsync(request.AgentId, token);
        var path = Marker(thread.Id);
        await File.WriteAllTextAsync(path + ".tmp", request.AgentId, token);
        File.Move(path + ".tmp", path);
        return Results.Ok(await Find(thread.Id, token));
    }

    // Queue edits need not advance the run revision. Bind resume to both.
    private static string Snapshot(ThreadSnapshot state) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new QueueCondition(state.Thread, state.PendingInputs))));

    public async Task<IResult> Queue(Guid id, CancellationToken token)
    {
        if (await Authorized(id, token) is not { } state)
            return Results.NotFound();
        return Results.Ok(new
        {
            snapshot = Snapshot(state),
            steering = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.Steering).Select(i => i.Text),
            followUp = state.PendingInputs.Where(i => i.Kind == QueuedInputKind.FollowUp).Select(i => i.Text)
        });
    }

    public async Task<IResult> Drain(Guid id, DrainRequest request, CancellationToken token)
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

    public Task Stop() => Task.WhenAll(_attached.Select(entry => entry.Value.StopSessionAsync(entry.Key)));
}
