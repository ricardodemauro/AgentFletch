using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore : IPersistentTaskStore
{
    private readonly ConcurrentDictionary<Guid, Guid> _taskOwners = new();

    // Limit the writer transaction to affected keys. Version and sequence
    // predicates cover the entire consistent input view, including absent rows.
    private sealed record LedgerDelta(Guid[] Tasks, Guid[] Notices, Guid[] Questions, Guid[] Receipts, Guid[] Runs)
    {
        public static LedgerDelta Prepare(TaskChange change)
        {
            var before = change.Previous ?? new TaskImage();
            var after = change.Next;
            var tasks = after.CreationOrder.Where(id => !before.Nodes.TryGetValue(id, out var prior) ||
                prior != after.Nodes[id] || before.Attached.Contains(id) != after.Attached.Contains(id)).ToArray();
            var notices = after.Published.Keys.Where(id => !before.Published.ContainsKey(id) ||
                before.Pending.ContainsKey(id) != after.Pending.ContainsKey(id) ||
                before.Requested.Contains(id) != after.Requested.Contains(id)).ToArray();
            var questions = tasks.Select(id => before.Nodes.GetValueOrDefault(id)?.Task.OpenQuestion?.QuestionId)
                .OfType<Guid>().ToArray();
            var receipts = after.AdmissionOrder.Where(id => !before.Receipts.ContainsKey(id) ||
                before.Authorized.Contains(id) != after.Authorized.Contains(id)).ToArray();
            var runs = after.Stops.Except(before.Stops).Union(after.Holds.SymmetricExcept(before.Holds));
            if (change.Recovery != null)
                runs = runs.Add(change.Recovery.RunId);
            return new(tasks, notices, questions, receipts, [.. runs]);
        }
    }

    private static async Task WriteLedgerAsync(ConversationDb db, TaskChange change, LedgerDelta delta, CancellationToken token)
    {
        var root = change.RootId;
        var image = change.Next;
        long creation = change.Previous?.CreationOrder.Count ?? 0;
        long admission = change.Previous?.AdmissionOrder.Count ?? 0;
        var rows = await db.Tasks.Where(x => x.Root == root && delta.Tasks.Contains(x.Task)).ToDictionaryAsync(x => x.Task, token);
        foreach (var id in delta.Tasks)
        {
            var node = image.Nodes[id];
            var task = node.Task;
            var link = task.Link;
            if (!rows.TryGetValue(id, out var row))
            {
                var b = task.Brief;
                row = new LedgerRow
                {
                    Root = root,
                    Task = id,
                    Creation = creation++,
                    ParentTask = link.ParentTaskId,
                    ParentThread = link.ParentThreadId,
                    ParentRun = link.ParentRunId,
                    CallId = link.CallId,
                    ChildThread = link.ChildThreadId,
                    TargetId = link.TargetId,
                    Episode = node.Episode,
                    Depth = node.Depth,
                    WorkerOwned = node.WorkerOwned,
                    Mode = link.Mode,
                    ContinueParent = task.ContinueParent,
                    Objective = b.Objective,
                    RelevantContext = b.RelevantContext,
                    PriorDecisions = b.PriorDecisions,
                    Constraints = b.Constraints,
                    ExpectedResult = b.ExpectedResult
                };
                rows.Add(id, row);
                db.Tasks.Add(row);
                for (int i = 0; i < task.SharedUserOrdinals.Length; i++)
                    db.FrozenPairs.Add(new PairRow
                    {
                        Task = id,
                        PairPosition = i,
                        UserOrdinal = task.SharedUserOrdinals[i],
                        UserMessage = JsonSerializer.Serialize(Transcript.Write(node.FrozenHistory[i * 2])),
                        FinalMessage = JsonSerializer.Serialize(Transcript.Write(node.FrozenHistory[i * 2 + 1]))
                    });
            }
            row.Attached = image.Attached.Contains(id);
            row.Status = task.Status;
            row.Reserved = node.Reserved;
            row.Questions = node.Questions;
            row.ClosingStatus = node.Closing?.Status;
            row.ClosingText = node.Closing?.Text;
            row.ClosingFailure = node.Closing?.Failure;
            row.Failure = task.Outcome?.Failure;
            row.OutcomeText = task.Outcome?.Text;
        }
        var questions = await (from q in db.Questions
                               join node in db.Tasks on q.Task equals node.Task
                               where node.Root == root && delta.Questions.Contains(q.Question)
                               select q).ToDictionaryAsync(x => x.Question, token);
        var deliveries = await db.Deliveries.Where(x => x.Root == root && delta.Notices.Contains(x.Delivery)).ToDictionaryAsync(x => x.Delivery, token);
        foreach (var id in delta.Notices)
        {
            var item = image.Published[id];
            if (!deliveries.TryGetValue(id, out var row))
            {
                row = new DeliveryRow
                {
                    Root = root,
                    Task = item.TaskId,
                    Delivery = id,
                    Destination = item.ToThreadId,
                    Kind = item.Kind,
                    Position = item.Position,
                    Question = item.QuestionId,
                    Text = item.Text
                };
                db.Deliveries.Add(row);
                if (item.Kind == DeliveryKind.Question)
                {
                    var key = item.QuestionId!.Value;
                    var source = image.Questions[key];
                    var q = new QuestionRow { Question = key, Task = item.TaskId, Text = item.Text!, AskingRun = source.Run, CallId = source.Call };
                    questions.Add(key, q);
                    db.Questions.Add(q);
                }
            }
            row.Requested = image.Requested.Contains(id);
            row.State = image.Pending.ContainsKey(id) ? "Pending" : image.Retired.Contains(id) ? "Retired" : "Consumed";
        }
        foreach (var (id, q) in questions)
        {
            if (image.Answered.TryGetValue(id, out var archive))
            {
                if (q.State != "Answered")
                    db.Answers.Add(new AnswerRow
                    {
                        Task = q.Task,
                        Question = id,
                        QuestionDelivery = archive.QuestionDeliveryId,
                        ParentRun = archive.ParentRunId,
                        CallId = archive.CallId,
                        AnswerDelivery = archive.Answer.DeliveryId
                    });
                q.State = "Answered";
            }
            else
                q.State = image.Nodes[q.Task].Task.OpenQuestion?.QuestionId == id ? "Open" : "Invalidated";
        }
        var receipts = await db.Receipts.Where(x => x.Root == root && delta.Receipts.Contains(x.Delivery)).ToDictionaryAsync(x => x.Delivery, token);
        foreach (var id in delta.Receipts)
        {
            if (!receipts.TryGetValue(id, out var r))
            {
                var receipt = image.Receipts[id];
                r = new ReceiptRow { Root = root, Delivery = id, Destination = receipt.Delivery.ToThreadId, Run = receipt.RunId, Admission = admission++ };
                db.Receipts.Add(r);
                receipts.Add(id, r);
            }
            r.Authorized = image.Authorized.Contains(id);
        }
        foreach (var active in await db.TaskRuns.Where(x => x.Root == root && delta.Runs.Contains(x.Run)).ToListAsync(token))
        {
            active.StopRequested = image.Stops.Contains(active.Run);
            active.EffectHold = image.Holds.Contains(active.Run);
            if (change.Recovery?.RunId == active.Run)
                active.RecoveryOperation = change.Operation;
        }
    }

    private static string Kind(TaskChange c) => c.ExpectedVersion == null ? "CreateRoot" : c.Clearance != null ? "ClearEffectHold" :
        c.Recovery != null ? "Recover" : c.Claim != null ? "Admit" : c.Terminal != null ? "Settle" : c.Authorization != null ? "Authorize" : "Transition";

    private static StampRow Evidence(TaskChange c)
    {
        var image = c.Next;
        var obs = c.Recovery ?? c.Clearance;
        var run = c.Claim?.Run.Id ?? c.Terminal?.Id ?? c.Authorization ?? obs?.RunId;
        return new StampRow
        {
            Root = c.RootId,
            Operation = c.Operation,
            Version = image.Version,
            ChangeSequence = image.Sequence,
            Kind = Kind(c),
            Run = run,
            Revision = run.HasValue ? image.Owners[run.Value].Revision : null,
            ObservationDigest = obs == null ? null : TaskEvidence.Digest(obs),
            Digest = TaskEvidence.Digest(new
            {
                c.Operation,
                c.RootId,
                c.ExpectedVersion,
                c.Expected?.Thread,
                c.Expected?.PendingInputs,
                c.Create,
                c.Claim?.Run,
                c.Claim?.Lease,
                Inputs = c.Claim?.Inputs.Select(Transcript.Write),
                c.Terminal,
                Final = c.Final == null ? null : Transcript.Write(c.Final),
                Pairs = c.InterruptedPairs.Select(Transcript.Write),
                image.Version,
                image.Sequence,
                image.Policy,
                image.Paused,
                image.Wake,
                image.NextPosition,
                Tasks = image.CreationOrder.Select(id => new
                {
                    image.Nodes[id].Task,
                    image.Nodes[id].Reserved,
                    image.Nodes[id].Closing,
                    Frozen = image.Nodes[id].FrozenHistory.Select(Transcript.Write)
                }),
                Items = image.Published.Values.OrderBy(x => x.Position),
                Receipts = image.AdmissionOrder.Select(id => image.Receipts[id]),
                Answers = image.Answered.OrderBy(x => x.Key),
                Authorized = image.Authorized.Order(),
                Retired = image.Retired.Order(),
                Requested = image.Requested.Order(),
                Attached = image.Attached.Order(),
                Stops = image.Stops.Order(),
                Holds = image.Holds.Order(),
                Owners = image.Owners.OrderBy(x => x.Key)
            })
        };
    }

    async ValueTask<bool> IPersistentTaskStore.OperationUsedAsync(Guid operation, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.TaskCommits.AnyAsync(x => x.Operation == operation, token);
    }

    async ValueTask<bool> IPersistentTaskStore.ProveAsync(TaskChange change)
    {
        using var db = new ConversationDb(_options);
        using var tx = await db.Database.BeginTransactionAsync();
        var stamp = await db.TaskCommits.FindAsync(change.Operation);
        if (stamp == null)
        {
            // The non-deferred transaction is a writer barrier. An admission
            // that rolled back after handle acquisition can now release it.
            if (change.Claim is { } claim && _taskOwners.TryGetValue(claim.Run.Id, out var local) &&
                local == change.Next.Owners[claim.Run.Id].Nonce && !await db.Runs.AnyAsync(x => x.Id == claim.Run.Id))
                ReleaseTask(claim.Run.Id);
            return false;
        }
        var expected = Evidence(change);
        Require(Key(stamp) == Key(expected) && stamp.ObservationDigest == expected.ObservationDigest);
        if (change.Terminal != null && change.Recovery == null)
            ReleaseTask(change.Terminal.Id);
        return true;
    }

    private void ReleaseTask(Guid run)
    {
        _taskOwners.TryRemove(run, out _);
        if (_owners.TryRemove(run, out var handle))
            Release(handle);
    }

    private void RequireOwner(TaskRunRow owner)
    {
        if (!_taskOwners.TryGetValue(owner.Run, out var nonce) || nonce != owner.OwnerNonce || !_owners.ContainsKey(owner.Run))
            throw new InvalidOperationException("Unowned task run.");
    }

    async ValueTask<bool> IPersistentTaskStore.ApplyAsync(TaskChange change, CancellationToken token)
    {
        var root = change.RootId;
        var image = change.Next;
        var stamp = Evidence(change);
        var delta = LedgerDelta.Prepare(change);
        using var exclusive = change.Recovery is { } recovery ? Acquire(recovery.RunId) : null;
        using var db = new ConversationDb(_options);
        // A busy failure before BEGIN has no ambiguous commit. After BEGIN,
        // surface errors for independent proof, including COMMIT failures.
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(token);
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 && change.ExpectedVersion != null)
        {
            return false;
        }
        using var tx = transaction;
        var header = await db.TaskRoots.SingleOrDefaultAsync(x => x.Root == root, token);
        if (header?.Version != change.ExpectedVersion || image.Version != checked((change.ExpectedVersion ?? -1) + 1) ||
            image.Sequence != checked((header?.ChangeSequence ?? -1) + 1))
            return false;
        // A concurrent request on a different root can win the global ID.
        // Rescan so the original request is compared before any new write.
        if ((change.Recovery != null || change.Clearance != null) &&
            await db.TaskCommits.AnyAsync(x => x.Operation == change.Operation, token))
            return false;
        if (header == null)
        {
            Require(change.Create?.Id == root);
            await RequireCurrentAsync(db, change.Create!.AgentId, token);
            header = new TaskRootRow { Root = root, Policy = image.Policy, Factory = JsonSerializer.Deserialize<JsonElement>(image.Policy).GetProperty("Delegating").GetBoolean() };
            db.TaskRoots.Add(header);
        }
        Require(header.Policy == image.Policy);
        header.Version = image.Version;
        header.ChangeSequence = image.Sequence;
        header.Paused = image.Paused;
        header.WakeCompletion = image.Wake.Completion;
        header.WakeClarification = image.Wake.Clarification;
        header.NextCreation = image.CreationOrder.Count;
        header.NextPosition = image.NextPosition;
        header.NextAdmission = image.AdmissionOrder.Count;
        if (change.Create is { } created)
        {
            var now = DateTimeOffset.UtcNow;
            db.Threads.Add(new ThreadRow { Id = created.Id, AgentId = created.AgentId, CreatedUtc = now, UpdatedUtc = now });
            db.TaskMembers.Add(new MemberRow { Root = root, Thread = created.Id });
        }
        if (change.Authorization is Guid authorization)
        {
            var owner = await db.TaskRuns.SingleAsync(x => x.Run == authorization && x.Root == root, token);
            RequireOwner(owner);
            Require(!owner.StopRequested && await db.Threads.AnyAsync(x => x.Id == owner.Thread && x.ActiveRunId == authorization &&
                x.Revision == image.Owners[authorization].Revision, token));
        }
        if (change.Expected is { } expected)
        {
            var thread = await FindAsync(db, expected.Thread.Id, token);
            var pending = await InteractiveLedger.Pending(db, thread.Id).ToListAsync(token);
            if (thread.Snapshot() != expected.Thread || !pending.Select(x => x.Snapshot()).SequenceEqual(expected.PendingInputs) ||
                !await db.TaskMembers.AnyAsync(x => x.Root == root && x.Thread == thread.Id, token))
                return false;
            thread.UpdatedUtc = DateTimeOffset.UtcNow;
            if (change.Claim is { } claim)
            {
                // Pin the root revision even when a delivery admits its child. Settlement
                // and cancellation must remain possible after retirement.
                var source = thread.Id == root ? thread : await FindAsync(db, root, token);
                await RequireCurrentAsync(db, source.AgentId, token);
                Require(thread.ActiveRunId == null && image.Holds.IsEmpty && claim.Run.ThreadId == thread.Id &&
                    claim.Lease.Revision == thread.Revision + 1 && claim.Run.Id == claim.Lease.ActiveRunId);
                var owner = image.Owners[claim.Run.Id];
                foreach (var row in pending.Where(x => !claim.Remaining.Contains(x.Snapshot())))
                    row.State = "Claimed";
                thread.ActiveRunId = claim.Run.Id;
                thread.Revision = claim.Lease.Revision;
                db.Runs.Add(new RunRow
                {
                    Id = claim.Run.Id,
                    ThreadId = thread.Id,
                    Position = expected.Runs.Length,
                    Input = claim.Run.Input,
                    Status = RunStatus.Running,
                    Revision = thread.Revision,
                    StartedUtc = thread.UpdatedUtc
                });
                db.TaskRuns.Add(new TaskRunRow
                {
                    Root = root,
                    Thread = thread.Id,
                    Run = claim.Run.Id,
                    Episode = owner.Episode,
                    OwnerNonce = owner.Nonce,
                    AtQueueCap = owner.AtQueueCap
                });
                db.Messages.AddRange(claim.Inputs.Select(Transcript.Write));
            }
            if (change.Terminal is { } terminal)
            {
                Require(thread.ActiveRunId == terminal.Id && terminal.ThreadId == thread.Id);
                var owner = await db.TaskRuns.SingleAsync(x => x.Run == terminal.Id && x.Root == root, token);
                if (change.Recovery == null)
                    RequireOwner(owner);
                else
                    Require(change.Recovery.OwnerNonce == owner.OwnerNonce && change.Recovery.Revision == thread.Revision);
                var run = await db.Runs.SingleAsync(x => x.Id == terminal.Id && x.Status == RunStatus.Running && x.Revision == thread.Revision, token);
                var calls = await db.ToolInvocations.Where(x => x.RunId == terminal.Id).OrderBy(x => x.Position).ToListAsync(token);
                Apply(db, run, calls, expected.Messages.Length, terminal with { DeliveryId = null },
                    change.Final != null ? [change.Final] : change.InterruptedPairs);
                thread.Revision = run.Revision = checked(thread.Revision + 1);
                run.EndedUtc = thread.UpdatedUtc;
                thread.ActiveRunId = null;
            }
        }
        await WriteLedgerAsync(db, change, delta, token);
        db.TaskCommits.Add(stamp);
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        if (change.Claim is { } admitted)
        {
            var id = admitted.Run.Id;
            var handle = Acquire(id);
            if (!_owners.TryAdd(id, handle))
            {
                handle.Dispose();
                throw new InvalidOperationException("Duplicate claim.");
            }
            _taskOwners[id] = image.Owners[id].Nonce;
        }
        tx.Commit();
        if (change.Terminal != null && change.Recovery == null)
            ReleaseTask(change.Terminal.Id);
        return true;
    }
}
