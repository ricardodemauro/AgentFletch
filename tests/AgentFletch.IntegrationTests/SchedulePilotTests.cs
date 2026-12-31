using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Scheduling.Timers;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;
using Quartz;

namespace AgentFletch.IntegrationTests;

public sealed partial class ScheduleLedgerTests
{
    private const string Assignment = "A synthetic library opens at nine AM. Reply only with the opening hour as a single digit.";
    private const string Profile = "pilot/ollama/gpt-oss:120b/256/v1";

    // The test process never needs credentials. The optional controller owns a
    // new private directory and can release only the verified synthetic answer.
    private sealed class PilotClient(string? bridge, Func<bool> valid) : IChatClient
    {
        public int Calls;
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var system = messages.First();
            var input = messages.Skip(1).Single();
            if (system.Role != ChatRole.System || system.Text != new AgentIdentity("Pilot", "Pilot").Compose(""))
                throw new InvalidOperationException();
            if (Interlocked.Increment(ref Calls) != 1 || !valid() || options?.Tools?.Count > 0 ||
                input.Role != ChatRole.User || input.Text != "Host instruction\n" + Assignment ||
                input.Contents.Single() is not TextContent) throw new InvalidOperationException();
            var answer = "9";
            if (bridge != null)
            {
                var tmp = Path.Combine(bridge, "pending");
                await File.WriteAllTextAsync(tmp, input.Text, cancellationToken);
                File.Move(tmp, Path.Combine(bridge, "request"));
                var reply = Path.Combine(bridge, "settled");
                while (!File.Exists(reply)) await Task.Delay(100, cancellationToken);
                answer = await File.ReadAllTextAsync(reply, cancellationToken);
                if (answer != "9") throw new InvalidOperationException();
            }
            yield return new ChatResponseUpdate(ChatRole.Assistant, answer) { FinishReason = ChatFinishReason.Stop };
        }
    }

    [Fact]
    public async Task SingleQuartzPilot()
    {
        if (!OperatingSystem.IsLinux()) return;
        var bridge = Environment.GetEnvironmentVariable("AGENTFLETCH_PILOT_DIRECTORY");
        var directory = bridge ?? _folder.FullName;
        Assert.True(Path.IsPathFullyQualified(directory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        var store = await SqliteAgentStore.OpenAsync(directory, Token);
        var ledger = new SqliteScheduleLedger(store);
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();
        var now = clock.GetUtcNow();
        var definition = new ScheduleDefinition("Synthetic", Assignment, new Elapsed(now.AddSeconds(4), 1440), 0);
        await Apply(ledger, 0, new Provision("Pilot", Profile, definition), now);
        var root = (await ledger.ReadAsync(_address, Token)).Root;
        await Apply(ledger, 1, new ConfirmRoot(root), now);
        await Apply(ledger, 2, new BeginPlanning(), now);
        var plan = await ledger.ReadAsync(_address, Token);
        var slot = plan.Next!;
        var expires = now.AddMinutes(10);
        var grantFile = Path.Combine(directory, "grant");
        await File.WriteAllTextAsync(grantFile, JsonSerializer.Serialize(new
        {
            _address.Owner,
            _address.Schedule,
            root.ThreadId,
            root.Binding,
            slot.Revision,
            Occurrence = slot.Id,
            Expires = expires,
            Calls = 1,
            Tools = 0
        }), Token);
        bool current = true;
        bool Valid() => current && clock.GetUtcNow() < expires && clock.GetElapsedTime(started) < TimeSpan.FromMinutes(10);

        // No next trigger is projected. Only this exact callback can advance the ledger.
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var projection = new Projection(ledger, [_address], clock, async (address, key, ct) =>
        {
            if (address != _address || key != Projection.Key(plan)) return;
            await ledger.ApplyAsync(address, plan.Version, Guid.NewGuid(),
                new AdvancePlan(plan.Generation, slot.Id, false), clock.GetUtcNow(), ct);
            fired.TrySetResult();
        });
        await using (var timers = await TimerStore.OpenAsync(directory, true, projection, clock, Token))
        {
            await timers.Scheduler.Start(Token);
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        }
        var due = await ledger.ReadAsync(_address, Token);
        Assert.Equal(slot.Id, due.Waiting?.Id);
        var wake = new Wake(_address, root, slot.Id, slot.Revision, due.Version,
            (await store.ReadAsync(root.ThreadId, Token)).Thread.Revision);
        using var client = new PilotClient(bridge, Valid);
        var registry = new AgentRegistry([new AgentRegistration(new AgentDefinition("Pilot", "", client,
            limits: new RunLimits(maxModelCalls: 1, maxToolCalls: 0)))]);
        var authority = new WakeGrant(wake, registry.Get("Pilot"), _ => Valid());
        Admission result;
        try
        {
            result = await ledger.AdmitAsync(wake, registry, authority, clock, Token);
        }
        finally
        {
            current = false;
            File.Move(grantFile, grantFile + ".revoked");
            var latest = await ledger.ReadAsync(_address, Token);
            await Apply(ledger, latest.Version, new PausePlanning(), clock.GetUtcNow());
        }
        Assert.Equal(RunStatus.Completed, result.Execution!.Run.Status);
        var again = await SqliteAgentStore.OpenExistingAsync(directory, Token);
        var reopened = new SqliteScheduleLedger(again);
        await using var proof = await TimerStore.OpenAsync(directory, false, new(reopened, [_address], clock), clock, Token);
        Assert.Empty(await proof.Scheduler.GetTriggersOfJob(new JobKey(_address.Schedule.ToString("N")), Token));
        var prior = await reopened.AdmitAsync(wake, registry, authority, clock, Token);
        Assert.Null(prior.Execution);
        Assert.Equal(result.Receipt.RunId, prior.Receipt.RunId);
        var run = Assert.Single((await again.ReadAsync(root.ThreadId, Token)).Runs);
        Assert.Equal(run.Id, prior.Receipt.RunId);
        Assert.Equal(1, run.ModelCalls);
        Assert.Equal(0, run.ToolCalls);
        Assert.Equal(1, client.Calls);
    }
}
