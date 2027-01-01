using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class AgentRevisionTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);

    [Fact]
    public async Task RenamePinsHistoryAndArchiveCannotRebindEvenWithSameName()
    {
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        var first = await store.CreateAgentAsync("Editor", "Original brief", "demo-v1", Token);
        using var model = new ScriptedChatClient(new ChatScript([new ChatResponseUpdate(ChatRole.Assistant, "done")
            { FinishReason = ChatFinishReason.Stop }]));
        IChatClient? Permit(Guid id, string profile) => id == first.Id && profile == "demo-v1" ? model : null;
        var registration = await AgentRevision.ResolveAsync(store, first.Binding, Permit, Token);
        var original = new AgentRegistry([registration]).Get(first.Binding).Definition;
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(original.Id, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunAsync(new(original.Id, "wrong", model), thread.Id, "not allowed", Token));
        var result = await runner.RunAsync(original, thread.Id, "test", Token);
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        var request = Assert.Single(model.Requests);
        Assert.Equal(original.SystemInstructions, request.Messages[0].Text);
        Assert.Empty(original.ToolRegistry);
        Assert.Throws<ArgumentException>(() => new AgentRegistry([new(original, allowedSkills: ["example"])]));
        Assert.Throws<ArgumentException>(() => new AgentRegistry([registration, new(new AgentDefinition("other", "", model), [original.Id])]));

        var next = await store.ReviseAgentAsync(first.Id, first.Binding, "Reviewer", "New brief", Token);
        var reopened = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var current = (await AgentRevision.ResolveAsync(reopened, next.Binding, Permit, Token)).Definition;
        Assert.Equal(original.Identity.Id, current.Identity.Id);
        Assert.Equal("Reviewer", current.Identity.DisplayName);
        Assert.NotEqual(original.Id, current.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(original, thread.Id, "stale", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AgentRunner(reopened).RunAsync(current, thread.Id, "different revision", Token));
        await reopened.ArchiveAgentAsync(first.Id, next.Binding, Token);
        Assert.True((await store.CurrentAgentAsync(first.Id, Token))!.Archived);
        var replacement = await store.CreateAgentAsync("Editor", "Original brief", "demo-v1", Token);
        Assert.NotEqual(first.Id, replacement.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentRevision.ResolveAsync(store, first.Binding, Permit, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.CreateThreadAsync(current.Id, Token).AsTask());
        var history = await reopened.ReadAsync(thread.Id, Token);
        Assert.Equal(result.Run.Id, Assert.Single(history.Runs).Id);
        var saved = await reopened.ReadAgentAsync(history.Thread.AgentId, Token);
        Assert.Equal("Original brief", saved!.Instructions);
        Assert.Equal("Editor", saved.Name);
        Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionGrantCheckedAfterAdmissionAndBeforeQueue(bool revoked)
    {
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        var first = await store.CreateAgentAsync("Helper", "Guide", "demo-v1", Token);
        var row = await store.ReviseModelAsync(first.Id, first.Binding, first.Name, first.Instructions, "session-v1", Token);
        using var placeholder = new ScriptedChatClient();
        using var client = new ScriptedChatClient();
        var current = true;
        var registration = await AgentRevision.ResolveSessionAsync(store, row.Binding, placeholder,
            new(maxToolCalls: 0, maxModelCalls: 1), r => current && r.ProfileId == "session-v1", _ => client, Token);
        var agent = new AgentRegistry([registration]).Get(row.Binding).Definition;
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        await foreach (var item in runner.StreamAsync(agent, thread.Id, "hello", Token))
        {
            if (item is not RunStarted) continue;
            if (revoked) current = false;
            else await store.ArchiveAgentAsync(row.Id, row.Binding, Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.EnqueueAsync(agent, thread.Id,
                QueuedInputKind.FollowUp, "later", cancellationToken: Token).AsTask());
        }
        Assert.Empty(placeholder.Requests);
        Assert.Empty(client.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, thread.Id, "again", Token));
        Assert.Single((await store.ReadAsync(thread.Id, Token)).Runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationAfterAdmissionStopsModelDispatch(bool archive)
    {
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        var revision = await store.CreateAgentAsync("Helper", "", "local-v1", Token);
        using var client = new ScriptedChatClient();
        var allowed = true;
        var agent = (await AgentRevision.ResolveAsync(store, revision.Binding, (_, _) => allowed ? client : null, Token)).Definition;
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, Token);
        await foreach (var item in runner.StreamAsync(agent, thread.Id, "test", Token))
        {
            if (item is not RunStarted) continue;
            if (archive) await store.ArchiveAgentAsync(revision.Id, revision.Binding, Token);
            else allowed = false;
        }
        Assert.Empty(client.Requests);
        var state = await store.ReadAsync(thread.Id, Token);
        Assert.Null(state.Thread.ActiveRunId);
        Assert.NotEqual(RunStatus.Completed, Assert.Single(state.Runs).Status);
    }

    [Fact]
    public async Task CompetingEditsAndDivergentRestoreRequireExactToken()
    {
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        var first = await store.CreateAgentAsync("A", "", "demo-v1", Token);
        var backup = _folder.CreateSubdirectory("backup");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(backup.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Copy(Path.Combine(_folder.FullName, "agentfletch.db"), Path.Combine(backup.FullName, "agentfletch.db"));
        var other = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        using var barrier = new Barrier(2);
        var token = Token;
        Task<bool> Race(SqliteAgentStore writer, string name) => Task.Run(async () =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10), token)) throw new TimeoutException();
            try { await writer.ReviseAgentAsync(first.Id, first.Binding, name, "", token); return true; }
            catch (InvalidOperationException) { return false; }
        }, token);
        var results = await Task.WhenAll(Race(store, "B"), Race(other, "C"));
        Assert.NotEqual(results[0], results[1]);
        var winner = (await store.CurrentAgentAsync(first.Id, Token))!;
        Assert.Equal(2, winner.Revision);

        var restored = await SqliteAgentStore.OpenExistingAsync(backup.FullName, Token);
        var alternate = await restored.ReviseAgentAsync(first.Id, first.Binding, "D", "", Token);
        Assert.Equal(winner.Revision, alternate.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restored.ArchiveAgentAsync(first.Id, winner.Binding, Token).AsTask());
        Assert.Equal("D", (await restored.CurrentAgentAsync(first.Id, Token))!.Name);
    }
}
