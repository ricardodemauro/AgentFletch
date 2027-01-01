using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

[assembly: InternalsVisibleTo("AgentFletch.IntegrationTests")]
[assembly: InternalsVisibleTo("AgentFletch.Web")]
[assembly: InternalsVisibleTo("ProviderFixture")]

namespace AgentFletch.Scheduling.Sqlite;

// The local web session registers only the bounded tool-free profile.
internal sealed record Wake(ScheduleAddress Address, ScheduleRoot Root, Guid Occurrence, long Revision,
    long ExpectedVersion, long ExpectedThreadRevision);

// Trusted host policy must resolve the current owner, binding and grants on
// each check. A different registration (even with the same agent ID) needs
// fresh approval. The policy is local, synchronous and must not do I/O.
internal sealed record WakeGrant(Wake Wake, AgentRegistration Registration, Func<WakeGrant, bool> Current,
    ITool? Tool = null, ScriptPermit? Permit = null)
{
    internal bool Allows(Wake requested, AgentRegistration registration, string? tool)
    {
        try
        {
            return requested == Wake && ReferenceEquals(registration, Registration) &&
                (tool == null || Tool != null && tool == Tool.Name) && Current(this);
        }
        catch (Exception) { return false; }
    }
}

internal sealed record Admission(ScheduleReceipt Receipt, RunResult? Execution);

public sealed partial class SqliteScheduleLedger
{
    internal async Task<Admission> AdmitAsync(Wake wake, AgentRegistry registry,
        WakeGrant? grant, TimeProvider clock, CancellationToken token, TaskCompletionSource? admitted = null)
    {
        var definition = await RevisionAsync(wake.Address, wake.Revision, token);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { wake.Address, wake.Root, wake.Occurrence, wake.Revision, definition })));
        using (var check = store.OpenContext())
        {
            var root = await Owned(check, wake.Address, token);
            if (wake.Root != new ScheduleRoot(root.ThreadId, root.Agent, root.Binding))
                throw new InvalidOperationException("Schedule binding mismatch.");
            if (await Observe(check, wake, digest, token) is { } prior)
                return new(prior, null);
        }

        var registration = registry.Get(wake.Root.Agent);
        var agent = registration.Definition;
        bool Authorized(string? tool) => grant?.Allows(wake, registration, tool) == true &&
            (wake.Root.Binding != ScriptPermit.Profile
                ? grant.Permit == null
                : grant.Tool == null && agent.Limits.Timeout == TimeSpan.FromMinutes(2) &&
                  grant.Permit?.Matches(wake.Address, wake.Root, wake.Revision, clock.GetUtcNow()) == true &&
                  grant.Permit.TimeoutMinutes == Math.Min(2, definition.TimeoutMinutes));
        var toolCount = grant?.Tool == null ? 0 : 1;
        if (!registration.AllowedTargets.IsEmpty || !registration.AllowedSkills.IsEmpty ||
            registration.SkillRoot != null || registration.Workspace != null ||
            agent.Tools.Length != toolCount || agent.ToolRegistry.Count != toolCount ||
            toolCount == 1 && (!ReferenceEquals(agent.Tools[0], grant!.Tool) || agent.AllowTool == null) ||
            agent.Limits.MaxToolCalls != toolCount || agent.Limits.MaxModelCalls != toolCount + 1 ||
            !agent.Middleware.Model.IsEmpty || !agent.Middleware.Tool.IsEmpty)
            throw new InvalidOperationException("Unsupported unattended registration.");

        var snapshot = await store.ReadAsync(wake.Root.ThreadId, token);
        ScheduleReceipt? receipt = null;
        RunResult? result = null;
        var runner = new AgentRunner(store);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var done = new CancellationTokenSource();
        var budget = new WakeBudget(clock, definition.TimeoutMinutes, agent.Limits.Timeout);
        Task monitor = Task.CompletedTask;
        bool Allows(string? tool)
        {
            // Dispatch linearizes at this fresh committed read. Pause alone
            // leaves an admitted run authorized. Never keep a lock over I/O.
            if (grant?.Permit is { } expected)
            {
                using var db = store.OpenContext();
                var current = (from s in db.Schedules
                               join c in db.ScheduleChanges on new { Schedule = s.Id, s.Version } equals new { c.Schedule, c.Version }
                               where s.Id == wake.Address.Schedule && s.Owner == wake.Address.Owner &&
                                   s.Agent == wake.Root.Agent && s.Binding == wake.Root.Binding &&
                                   s.ThreadId == wake.Root.ThreadId && s.Revision == wake.Revision
                               select c).AsNoTracking().SingleOrDefault();
                if (current == null || Receipt(current).Permit != expected.Reserve()) return false;
            }
            return Authorized(tool) && !stop.IsCancellationRequested && !budget.Expired();
        }
        try
        {
            await foreach (var item in runner.StreamHostAsync(agent, snapshot, definition.Instruction,
                Reserve, Allows, budget.Expired, (wake.Address.Schedule, wake.Occurrence), stop.Token))
                if (item is RunEnded ended) result = ended.Result;
        }
        finally
        {
            done.Cancel();
            await monitor;
        }
        return new(receipt ?? throw new InvalidOperationException("Unconfirmed admission."), result);

        async Task<InputClaim?> Reserve(Run candidate)
        {
            try
            {
                var outcome = await ClaimAsync(wake, snapshot, candidate, definition, digest,
                    () => Authorized(null), grant?.Permit, budget, done.Token, token);
                receipt = outcome.Receipt;
                if (outcome.Claim != null)
                {
                    monitor = ObserveTimeoutAsync(candidate.Id, budget, stop);
                    admitted?.TrySetResult();
                }
                return outcome.Claim;
            }
            catch
            {
                // Even a post-commit transport failure cannot authorize execution.
                // Resolve on a new connection after disposal of the failed transaction.
                using var proof = store.OpenContext();
                await Owned(proof, wake.Address, CancellationToken.None);
                receipt = await Observe(proof, wake, digest, CancellationToken.None);
                if (receipt == null) throw;
                return null;
            }
        }
    }

    private static async Task<ScheduleReceipt?> Observe(ConversationDb db, Wake wake, string digest, CancellationToken token)
    {
        var prior = await db.ScheduleChanges.AsNoTracking().SingleOrDefaultAsync(
            c => c.Schedule == wake.Address.Schedule && c.AdmittedOccurrence == wake.Occurrence, token);
        if (prior == null) return null;
        var receipt = Receipt(prior);
        if (prior.Digest != digest || receipt.RunId != prior.RunId || prior.RunId == null)
            throw new InvalidOperationException("Conflicting admission.");
        return receipt;
    }

    private async Task<(ScheduleReceipt Receipt, InputClaim? Claim)> ClaimAsync(Wake wake, ThreadSnapshot snapshot,
        Run candidate, ScheduleDefinition definition, string digest, Func<bool> authorized, ScriptPermit? permit,
        WakeBudget budget, CancellationToken done, CancellationToken token)
    {
        using var db = store.OpenContext();
        using var tx = await db.Database.BeginTransactionAsync(token);
        var root = await Owned(db, wake.Address, token);
        if (await Observe(db, wake, digest, token) is { } prior)
            return (prior, null);

        var thread = await db.Threads.SingleAsync(t => t.Id == root.ThreadId, token);
        var slot = await db.Occurrences.SingleAsync(s => s.Schedule == root.Id && s.Id == wake.Occurrence, token);
        if (root.State != "Planning" || root.Version != wake.ExpectedVersion ||
            new ScheduleRoot(thread.Id, root.Agent, root.Binding) != wake.Root ||
            thread.AgentId != root.Agent || thread.RootId != null || thread.ActiveRunId != null ||
            thread.Snapshot() != snapshot.Thread || thread.Revision != wake.ExpectedThreadRevision ||
            slot.Revision != wake.Revision || slot.State is not ("Waiting" or "Manual") ||
            !snapshot.PendingInputs.IsEmpty || snapshot.Invocations.Any(i =>
                i.Status is not (InvocationStatus.Succeeded or InvocationStatus.Rejected) ||
                !snapshot.Runs.Any(r => r.Id == i.RunId)) ||
            snapshot.Runs.Any(r => r.Status is RunStatus.Running or RunStatus.Interrupted) ||
            await db.TaskMembers.AnyAsync(m => m.Thread == thread.Id, token) ||
            await db.QueuedInputs.AnyAsync(q => q.ThreadId == thread.Id && q.State == "Pending", token) ||
            await db.Runs.AnyAsync(r => r.ThreadId == thread.Id &&
                !db.ScheduleChanges.Any(c => c.Schedule == root.Id && c.RunId == r.Id), token))
            throw new InvalidOperationException("Stale, held or ineligible schedule.");

        var next = await Current(db, root.Id, "Planned", token) ?? throw new InvalidDataException();
        var last = await db.ScheduleChanges.SingleAsync(c => c.Schedule == root.Id && c.Version == root.Version, token);
        if (Receipt(last).Permit != permit || root.Revision != wake.Revision)
            throw new InvalidOperationException("Approval or revision changed.");
        var now = budget.Start(done);
        // Timer delivery can lag behind the clock. Reconcile the newer due
        // slot before claiming an older scheduled wake, even at equal instants.
        if (slot.State == "Waiting" && now >= next.Resolved)
            throw new InvalidOperationException("Reconcile overdue schedule first.");
        if (now < slot.Resolved || now < last.Recorded || !authorized())
            throw new InvalidOperationException("Not due or authority revoked.");

        // No external dispatch between claim and admission. Losing writers
        // observe the same receipt without ever obtaining a live run lease.
        root.Version = checked(root.Version + 1);
        slot.State = "Admitted";
        var receipt = new ScheduleReceipt(Guid.NewGuid(), root.Version, slot.Revision, "Admit", now,
            ScheduleState.Planning, null, Snapshot(next), [Snapshot(slot)], null, null,
            candidate.Id, now.AddMinutes(definition.TimeoutMinutes), now.Add(budget.Limit), permit?.Reserve());
        db.ScheduleChanges.Add(new ScheduleChangeRow
        {
            Schedule = root.Id,
            Version = root.Version,
            Revision = slot.Revision,
            Operation = receipt.Operation,
            Digest = digest,
            Recorded = now,
            AdmittedOccurrence = slot.Id,
            RunId = candidate.Id,
            Receipt = JsonSerializer.Serialize(receipt)
        });
        var claim = await store.CommitStartAsync(db, tx, thread, candidate with { Status = RunStatus.Running },
            [], [], now, token);
        return (receipt, claim);
    }
}
