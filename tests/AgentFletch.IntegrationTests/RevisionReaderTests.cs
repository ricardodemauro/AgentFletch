using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentFletch.IntegrationTests;

public sealed class RevisionReaderTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _folder.Delete(true);

    private static ChatScript Call(string id, string name, object args, ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(id, name,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!)])
        { FinishReason = ChatFinishReason.ToolCalls }], barrier);

    private static ChatScript Done() => new([new ChatResponseUpdate(ChatRole.Assistant, "done")
    { FinishReason = ChatFinishReason.Stop }]);

    [Fact]
    public async Task LegacyDefinitionsUpgradeWithoutAccessAndEditsRequireCurrentRevision()
    {
        var id = Guid.NewGuid();
        var binding = "af-revision:v1:" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(_folder.FullName, "agentfletch.db");
        using (var db = new ConversationDb(new DbContextOptionsBuilder<ConversationDb>()
            .UseSqlite($"Data Source={file};Pooling=false").Options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20270101143444_AgentRevisions", Token);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO AgentRevisions(Id,Revision,Binding,Name,Instructions,ProfileId,Archived)
                VALUES({id},1,{binding},'Original','old','demo-v1',0)
                """, Token);
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var store = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var original = await store.CurrentAgentAsync(id, Token);
        Assert.Null(original!.ReadScope);
        Assert.Equal(binding, original.Binding);
        var scope = new AgentReadScope("manual", ["read_file", "glob"], ["summary-v1"]);
        var changed = await store.ReviseAccessAsync(id, binding, "Updated", "", scope, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ReviseAccessAsync(id, binding, "Stale", "", null, Token).AsTask());
        var reopened = await SqliteAgentStore.OpenExistingAsync(_folder.FullName, Token);
        var current = (await reopened.CurrentAgentAsync(id, Token))!;
        Assert.Equal(changed.Binding, current.Binding);
        Assert.Equal(["glob", "read_file"], current.ReadScope!.Readers);
        Assert.Equal("manual", current.ReadScope.Alias);
        Assert.Equal("summary-v1", Assert.Single(current.ReadScope.Skills));
        Assert.Null((await reopened.ReviseAccessAsync(id, current.Binding, "Updated", "", null, Token)).ReadScope);
        Assert.Equal("old", (await reopened.ReadAgentAsync(binding, Token))!.Instructions);
        Assert.Throws<ArgumentException>(() => new AgentReadScope("../private", ["glob"], []));
        Assert.Throws<ArgumentException>(() => new AgentReadScope("manual", ["write_file"], []));
    }

    [Fact]
    public async Task ScopedRegistrationsReadOnlyTheirExportAndLoadOnlyTheirOwnRecipe()
    {
        if (!OperatingSystem.IsLinux()) return;
        var area = _folder.CreateSubdirectory("manual");
        File.WriteAllText(Path.Join(area.FullName, "guide.txt"), "local fact");
        var other = Path.Join(_folder.FullName, "outside.txt");
        File.WriteAllText(other, "outside fact");
        File.CreateSymbolicLink(Path.Join(area.FullName, "link"), other);
        foreach (var skill in new[] { "summary", "review" })
            File.WriteAllText(Path.Join(_folder.CreateSubdirectory(skill).FullName, "SKILL.md"), skill + " recipe");
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        async Task<AgentRevision> Create(string name, AgentReadScope scope)
        {
            var row = await store.CreateAgentAsync(name, "", "demo-v1", Token);
            return await store.ReviseAccessAsync(row.Id, row.Binding, name, "", scope, Token);
        }
        var reader = await Create("Reporter", new("manual", ["read_file"], ["summary"]));
        var reviewer = await Create("Reviewer", new(null, [], ["review"]));
        const string root = "project";
        using var a = new ScriptedChatClient(Call("load", "load_skill", new { skill_id = "summary" }),
            Call("read", "read_file", new { root, path = "guide.txt" }),
            Call("escape", "read_file", new { root, path = "../outside.txt" }),
            Call("link", "read_file", new { root, path = "link" }), Done(), Done());
        using var b = new ScriptedChatClient(Call("wrong", "load_skill", new { skill_id = "summary" }),
            Call("read", "read_file", new { root, path = "guide.txt" }), Done());
        ValueTask<AgentRegistration> Bind(AgentRevision row, IChatClient model, string? alias, string? global = null) =>
            RevisionReaders.ResolveAsync(store, row.Binding, model, r => r.Id == row.Id && r.ProfileId == "demo-v1",
                alias, _folder.FullName, ["read_file"], [new("summary", "Summarize"), new("review", "Review")],
                null, global ?? _folder.FullName, Token);
        await Assert.ThrowsAsync<ArgumentException>(() => Bind(reader, a, "manual", "relative").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bind(reader, a, "changed").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentRevision.ResolveAsync(store, reader.Binding, (_, _) => a, Token).AsTask());
        var registered = await Bind(reader, a, "manual");
        File.WriteAllText(Path.Join(_folder.FullName, "summary", "SKILL.md"), "changed");
        var registry = new AgentRegistry([registered, await Bind(reviewer, b, null)], _folder.FullName);
        var agent = registry.Get(reader.Binding).Definition;
        Assert.Throws<ArgumentException>(() => new AgentRegistry([new(agent, allowedSkills: ["review"])]));
        var runner = new AgentRunner(store);
        var first = await runner.CreateThreadAsync(reader.Binding, Token);
        var second = await runner.CreateThreadAsync(reviewer.Binding, Token);
        await runner.RunAsync(agent, first.Id, "inspect", Token);
        var calls = (await store.ReadAsync(first.Id, Token)).Invocations;
        Assert.Contains("summary recipe", calls[0].Result!.Text);
        Assert.Contains("local fact", calls[1].Result!.Text);
        Assert.All(calls.Skip(2), c => Assert.Contains("denied", c.Result!.Text));
        Assert.Equal(4, calls.Length);
        await runner.RunAsync(agent, first.Id, "again", Token);
        static string LoadedResult(ChatRequest request) => (string)request.Messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "load").Result!;
        Assert.Contains("summary recipe", LoadedResult(a.Requests[1]));
        Assert.Equal("{}", LoadedResult(a.Requests.Last()));
        await runner.RunAsync(registry.Get(reviewer.Binding).Definition, second.Id, "inspect", Token);
        var denied = (await store.ReadAsync(second.Id, Token)).Invocations;
        Assert.Equal(2, denied.Length);
        Assert.All(denied, i => Assert.Equal(InvocationStatus.Rejected, i.Status));
        await store.ArchiveAgentAsync(reader.Id, reader.Binding, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, first.Id, "stale", Token));
        Assert.Equal(4, (await store.ReadAsync(first.Id, Token)).Invocations.Length);
    }

    [Fact]
    public async Task RevokedDuringModelStopsReadAndBlocksNextAdmission()
    {
        if (!OperatingSystem.IsLinux()) return;
        var store = await SqliteAgentStore.OpenAsync(_folder.FullName, Token);
        var first = await store.CreateAgentAsync("Reader", "", "demo-v1", Token);
        var row = await store.ReviseAccessAsync(first.Id, first.Binding, "Reader", "",
            new("manual", ["read_file"], []), Token);
        File.WriteAllText(Path.Join(_folder.CreateSubdirectory("manual").FullName, "file"), "never read");
        var barrier = new ChatBarrier();
        using var client = new ScriptedChatClient(Call("read", "read_file", new { root = "project", path = "file" }, barrier));
        var live = true;
        var agent = (await RevisionReaders.ResolveAsync(store, row.Binding, client, _ => live, "manual",
            _folder.FullName, ["read_file"], [], null, null, Token)).Definition;
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(row.Binding, Token);
        var running = runner.RunAsync(agent, thread.Id, "read", Token);
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        live = false;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.EnqueueAsync(agent, thread.Id, QueuedInputKind.FollowUp, "later", cancellationToken: Token).AsTask());
            Assert.Empty((await store.ReadAsync(thread.Id, Token)).PendingInputs);
        }
        finally { barrier.Release(); }
        await running;
        var receipt = Assert.Single((await store.ReadAsync(thread.Id, Token)).Invocations);
        Assert.Equal(InvocationStatus.Rejected, receipt.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(agent, thread.Id, "again", Token));
        Assert.Single(client.Requests);
    }
}
