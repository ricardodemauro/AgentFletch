using System.Runtime.InteropServices;
using System.Text;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

public sealed class SingleReadTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory();
    private readonly CancellationTokenSource _session = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Name = "README.md";
    private const string Fact = "The demo opens on Tuesday.\n";
    private string Root => Path.Combine(_home.FullName, "manual");
    private string FilePath => Path.Combine(Root, Name);
    private readonly ScheduleProbes.ManualClock _clock = new(DateTimeOffset.UtcNow);
    private SingleRead.Model _model = new("llama3.2:1b", new string('a', 64), Guid.NewGuid());

    private ValueTask<SingleRead.Model?> Inventory(ModelContext _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new(_model);
    }

    public void Dispose()
    {
        _session.Dispose();
        _home.Delete(true);
    }

    private static ChatScript Read(string path = Name, ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("one", "read_file",
            new Dictionary<string, object?> { ["path"] = path })]) { FinishReason = ChatFinishReason.ToolCalls }], barrier);

    private static ChatScript Answer() => new([new ChatResponseUpdate(ChatRole.Assistant, "Tuesday (README.md, line 1).")
    { FinishReason = ChatFinishReason.Stop }]);

    private async Task<(SqliteAgentStore Store, SingleRead Grant)> Prepare()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(FilePath, Fact);
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(Path.Join(Root, "other.txt"), "private-sentinel");
        var store = await SqliteAgentStore.OpenAsync(_home.FullName, Token);
        var agent = await store.CreateAgentAsync("Reviewer", "Cite the source.", SingleRead.Profile,
            new("manual", ["read_file"], []), Token);
        return (store, new SingleRead(Root, new(agent, _model, "When does the demo open?",
            Document.Hash(Encoding.UTF8.GetBytes(Fact))), _session.Token, _clock));
    }

    [Fact]
    public async Task OnePinOneRunOneReceiptEvenWithConcurrentApprovalAndReopen()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        var barrier = new ChatBarrier();
        using var client = new ScriptedChatClient(Read(barrier: barrier), Answer());
        Task<RunResult> Start(IAgentStore s) =>
            grant.RunAsync(s, _session.Token, grant.Pending, () => (_model, client), Token, Inventory);
        var running = Start(store);
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(store));
        barrier.Release();
        var result = await running;
        Assert.Equal(RunStatus.Completed, result.Run.Status);
        Assert.Equal(2, client.Requests.Length);
        Assert.Equal("read_file", Assert.Single(client.Requests[0].Options!.Tools!).Name);
        var message = Assert.Single(client.Requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Contains("Tuesday", Assert.IsType<string>(message.Result));
        var reopened = await SqliteAgentStore.OpenExistingAsync(_home.FullName, Token);
        var snapshot = await reopened.ReadAsync(result.Run.ThreadId, Token);
        Assert.Contains(snapshot.Messages.Last().Content, block => block is TextBlock { Text: "Tuesday (README.md, line 1)." });
        var receipt = Assert.Single(snapshot.Invocations);
        Assert.Equal(result.Run.Id, receipt.RunId);
        Assert.Equal(InvocationStatus.Succeeded, receipt.Status);
        Assert.Equal(message.CallId, receipt.Call.CallId);
        Assert.Contains(grant.Pending.FileDigest, receipt.Result!.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(reopened));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentRevision.ResolveAsync(reopened,
            grant.Pending.Agent.Binding, (_, _) => client, Token).AsTask());
        Assert.Single((await reopened.ReadAsync(result.Run.ThreadId, Token)).Runs);
    }
    [Theory]
    [InlineData("same-bytes-new-inode")]
    [InlineData("same-inode-new-bytes")]
    [InlineData("symlink")]
    [InlineData("public")]
    [InlineData("directory")]
    [InlineData("other-session")]
    [InlineData("other-review")]
    [InlineData("model-digest")]
    [InlineData("model-tag")]
    [InlineData("replacement")]
    [InlineData("archive")]
    public async Task StaleSelectionCannotStart(string change)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        using var client = new ScriptedChatClient();
        using var foreign = new CancellationTokenSource();
        var approval = grant.Pending;
        var session = _session.Token;
        switch (change)
        {
            case "same-bytes-new-inode":
                File.Delete(FilePath);
                File.WriteAllText(FilePath, Fact);
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                break;
            case "same-inode-new-bytes":
                File.WriteAllText(FilePath, Fact.Replace("Tuesday", "January", StringComparison.Ordinal));
                break;
            case "symlink":
                File.Move(FilePath, FilePath + ".old");
                File.CreateSymbolicLink(FilePath, FilePath + ".old");
                break;
            case "directory": File.SetUnixFileMode(Root, File.GetUnixFileMode(Root) | UnixFileMode.OtherExecute); break;
            case "public": File.SetUnixFileMode(FilePath, File.GetUnixFileMode(FilePath) | UnixFileMode.OtherRead); break;
            case "other-session": session = foreign.Token; break;
            case "other-review": approval = approval with { }; break;
            case "model-digest": _model = _model with { Digest = new string('b', 64) }; break;
            case "model-tag": _model = _model with { Tag = "different" }; break;
            case "replacement": _model = _model with { Generation = Guid.NewGuid() }; break;
            case "archive": await store.ArchiveAgentAsync(approval.Agent.Id, approval.Agent.Binding, Token); break;
            default: throw new ArgumentException(change);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            grant.RunAsync(store, session, approval, () => (_model, client), Token, Inventory));
        Assert.Empty(client.Requests);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("revoke")]
    [InlineData("expired")]
    [InlineData("edited")]
    [InlineData("swapped")]
    [InlineData("other.txt")]
    [InlineData("../README.md")]
    public async Task NoDisclosureAfterFailedReadOrRevocation(string change)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var barrier = new ChatBarrier();
        string path = change is "other.txt" or "../README.md" ? change : Name;
        using var client = new ScriptedChatClient(Read(path, barrier), Answer());
        var run = grant.RunAsync(store, _session.Token, grant.Pending, () => (_model, client), cancellation.Token, Inventory);
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        switch (change)
        {
            case "cancel": cancellation.Cancel(); break;
            case "revoke": _session.Cancel(); break;
            case "expired": _clock.Advance(TimeSpan.FromMinutes(2), deliver: false); break;
            case "swapped": File.WriteAllText(FilePath, "Changed after admission.\n"); break;
            case "edited":
                var row = grant.Pending.Agent;
                await store.ReviseAgentAsync(row.Id, row.Binding, "Edited", "", Token);
                break;
        }
        barrier.Release();
        var result = await run;
        Assert.NotEqual(RunStatus.Completed, result.Run.Status);
        Assert.Single(client.Requests);
        var snapshot = await store.ReadAsync(result.Run.ThreadId, Token);
        Assert.All(snapshot.Invocations, i => Assert.Null(i.StartedUtc));
    }
    [Theory]
    [InlineData("expired")]
    [InlineData("inventory")]
    [InlineData("replaced")]
    [InlineData("cancelled")]
    public async Task ChangesAfterSuccessfulReceiptStillPreventSecondModelDispatch(string change)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        using var client = new ScriptedChatClient(Read(), Answer());
        var gate = new ChatBarrier();
        async ValueTask<SingleRead.Model?> Inspect(ModelContext context, CancellationToken ct)
        {
            if (context.CallNumber == 1) return _model;
            await gate.WaitAsync(ct);
            return change == "inventory" ? _model with { Digest = new string('b', 64) } : _model;
        }
        var run = grant.RunAsync(store, _session.Token, grant.Pending, () => (_model, client), Token, Inspect);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
        if (change == "expired") _clock.Advance(TimeSpan.FromMinutes(2), deliver: false);
        if (change == "replaced") File.WriteAllText(FilePath, "changed");
        if (change == "cancelled") _session.Cancel();
        gate.Release();
        var result = await run;
        Assert.NotEqual(RunStatus.Completed, result.Run.Status);
        Assert.Single(client.Requests);
        var snapshot = await store.ReadAsync(result.Run.ThreadId, Token);
        Assert.Equal(InvocationStatus.Succeeded, Assert.Single(snapshot.Invocations).Status);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectBatchOrSecondReadWithoutAnotherEffect(bool batch)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        var second = new FunctionCallContent("two", "read_file", new Dictionary<string, object?> { ["path"] = Name });
        var first = Read();
        if (batch) first.Updates[0].Contents.Add(second);
        using var client = new ScriptedChatClient(first, new ChatScript(
            [new ChatResponseUpdate(ChatRole.Assistant, [second]) { FinishReason = ChatFinishReason.ToolCalls }]));
        var result = await grant.RunAsync(store, _session.Token, grant.Pending, () => (_model, client), Token, Inventory);
        Assert.Equal(RunFailure.Limit, result.Run.Failure);
        var snapshot = await store.ReadAsync(result.Run.ThreadId, Token);
        Assert.Equal(batch ? 0 : 1, snapshot.Invocations.Length);
        Assert.Equal(batch ? 1 : 2, client.Requests.Length);
    }

    private sealed class Retire(InvocationStatus status, Action revoke)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public override void TransactionCommitted(System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData)
        {
            if (eventData.Context is ConversationDb db && db.ToolInvocations.Local.Any(i => i.Status == status))
                revoke();
        }
    }

    [Theory]
    [InlineData(InvocationStatus.Pending, InvocationStatus.Rejected)]
    [InlineData(InvocationStatus.Executing, InvocationStatus.Uncertain)]
    public async Task RetirementAtReservationDoesNotReleaseFileOrReplay(InvocationStatus checkpoint, InvocationStatus expected)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        var (store, pin) = await Prepare();
        using var grant = pin;
        using var client = new ScriptedChatClient(Read(), Answer());
        var monitored = new SqliteAgentStore(store, new Retire(checkpoint, () => _model = _model with { Generation = Guid.Empty }));
        var result = await grant.RunAsync(monitored, _session.Token, grant.Pending, () => (_model, client), Token, Inventory);
        Assert.NotEqual(RunStatus.Completed, result.Run.Status);
        var reopened = await SqliteAgentStore.OpenExistingAsync(_home.FullName, Token);
        var state = await reopened.ReadAsync(result.Run.ThreadId, Token);
        var receipt = Assert.Single(state.Invocations);
        Assert.Equal(expected, receipt.Status);
        Assert.DoesNotContain("Tuesday", receipt.Result?.Text ?? "");
        Assert.Single(state.Runs);
        Assert.Single(client.Requests);
    }
}
