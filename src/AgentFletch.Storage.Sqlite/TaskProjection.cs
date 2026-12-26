using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    public async ValueTask<TaskState> ReadTasksAsync(Guid rootThreadId, CancellationToken token = default)
    {
        var view = await ReadViewAsync(rootThreadId, token);
        return view.Image.Read(view.Threads[rootThreadId]);
    }

    async ValueTask<long> IPersistentTaskStore.SequenceAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.TaskRoots.Where(x => x.Root == root).Select(x => x.ChangeSequence).SingleAsync(token);
    }

    ValueTask<TaskView> IPersistentTaskStore.ReadViewAsync(Guid root, CancellationToken token) =>
        ReadViewAsync(root, token);

    async ValueTask<bool> IPersistentTaskStore.ForeignAsync(Guid root, Guid id, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.Tasks.AnyAsync(x => x.Task == id && x.Root != root, token) ||
            await db.Deliveries.AnyAsync(x => x.Delivery == id && x.Root != root, token);
    }

    async ValueTask<ImmutableHashSet<Guid>> IPersistentTaskStore.StoppedAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        var ids = await (from task in db.TaskRuns
                         join thread in db.Threads on task.Thread equals thread.Id
                         where task.Root == root && task.StopRequested && thread.ActiveRunId == task.Run
                         select task.Run).ToListAsync(token);
        return [.. ids];
    }

    private static void Require(bool valid)
    {
        if (!valid)
            throw new InvalidDataException("Inconsistent delegation data.");
    }

    private async ValueTask<TaskView> ReadViewAsync(Guid root, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await db.Database.OpenConnectionAsync(token);
        using var read = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        db.Database.UseTransaction(read);
        var header = await db.TaskRoots.SingleOrDefaultAsync(x => x.Root == root, token) ?? throw new KeyNotFoundException();
        using var policy = JsonDocument.Parse(header.Policy);
        Require(header.Factory == policy.RootElement.GetProperty("Delegating").GetBoolean());
        var threads = ImmutableDictionary.CreateBuilder<Guid, ThreadSnapshot>();
        foreach (var thread in await (from member in db.TaskMembers
                                      join row in db.Threads on member.Thread equals row.Id
                                      where member.Root == root
                                      select row).ToListAsync(token))
        {
            Require(thread.RootId == null);
            threads.Add(thread.Id, await SnapshotAsync(db, thread, token));
        }
        var tasks = await db.Tasks.Where(x => x.Root == root).OrderBy(x => x.Creation).ToListAsync(token);
        var pairs = (await (from pair in db.FrozenPairs
                            join node in db.Tasks on pair.Task equals node.Task
                            where node.Root == root
                            orderby pair.PairPosition
                            select pair).ToListAsync(token)).ToLookup(x => x.Task);
        var questions = (await (from q in db.Questions
                                join node in db.Tasks on q.Task equals node.Task
                                where node.Root == root
                                select q).ToListAsync(token)).ToDictionary(x => x.Question);
        var answers = await (from answer in db.Answers
                             join node in db.Tasks on answer.Task equals node.Task
                             where node.Root == root
                             select answer).ToListAsync(token);
        var items = await db.Deliveries.Where(x => x.Root == root).OrderBy(x => x.Position).ToListAsync(token);
        var receipts = await db.Receipts.Where(x => x.Root == root).OrderBy(x => x.Admission).ToListAsync(token);
        var owners = await (from owner in db.TaskRuns
                            join run in db.Runs on owner.Run equals run.Id
                            where owner.Root == root
                            select new { Owner = owner, run.Revision }).ToListAsync(token);
        var recovered = await db.TaskCommits.Where(x => x.Root == root && x.Kind == "Recover").ToListAsync(token);
        var cleared = await db.TaskCommits.Where(x => x.Root == root && x.Kind == "ClearEffectHold").ToListAsync(token);
        Require(await db.TaskCommits.LongCountAsync(x => x.Root == root, token) == header.ChangeSequence + 1);
        read.Commit();

        Require(threads.ContainsKey(root) && threads.Count == tasks.Count + 1 && header.NextCreation == tasks.Count &&
            header.NextPosition == items.Count && header.NextAdmission == receipts.Count);
        var runs = threads.Values.SelectMany(s => s.Runs).ToDictionary(x => x.Id);
        Require(runs.Count == owners.Count && owners.All(x => runs[x.Owner.Run].ThreadId == x.Owner.Thread));
        var nodes = ImmutableDictionary.CreateBuilder<Guid, TaskLedger>();
        var byThread = ImmutableDictionary.CreateBuilder<Guid, Guid>();
        var grouped = questions.Values.ToLookup(x => x.Task);
        foreach (var row in tasks)
        {
            var link = new TaskLink(row.Task, row.Mode, root, row.ParentTask, row.ParentThread, row.ParentRun, row.CallId, row.ChildThread, row.TargetId);
            var parent = row.ParentTask is Guid key ? nodes[key] : null;
            Require(row.Creation == nodes.Count && row.Depth == (parent?.Depth ?? 0) + 1 &&
                row.ParentThread == (parent?.Link.ChildThreadId ?? root) && row.ChildThread != root &&
                threads[row.ChildThread].Thread.AgentId == row.TargetId &&
                row.WorkerOwned == (row.Mode == DelegationMode.Detached || parent?.WorkerOwned == true) &&
                row.Questions == grouped[row.Task].Count());
            var brief = new TaskBrief(row.Objective, row.RelevantContext, row.PriorDecisions, row.Constraints, row.ExpectedResult);
            var open = grouped[row.Task].SingleOrDefault(q => q.State == "Open");
            Require((open != null) == (row.Status == DelegationStatus.WaitingForParent));
            var outcome = row.Status >= DelegationStatus.Completed ? new TaskOutcome(row.Status, row.OutcomeText, row.Failure) : null;
            var closing = row.ClosingStatus is { } status ? new TaskOutcome(status, row.ClosingText, row.ClosingFailure) : null;
            var history = pairs[row.Task].SelectMany((p, index) =>
            {
                var user = Transcript.Read(JsonSerializer.Deserialize<MessageRow>(p.UserMessage)!);
                var final = Transcript.Read(JsonSerializer.Deserialize<MessageRow>(p.FinalMessage)!);
                Require(p.PairPosition == index && user.ThreadId == row.ParentThread && final.ThreadId == row.ParentThread &&
                    user.RunId == final.RunId && user.Ordinal == p.UserOrdinal && final.Ordinal == user.Ordinal + 1 &&
                    user.Role == MessageRole.User && final.Role == MessageRole.Assistant && final.Content.All(b => b is TextBlock));
                return new[] { user, final };
            }).ToImmutableArray();
            var task = new LinkedTask(link, row.ContinueParent, brief, [.. pairs[row.Task].Select(p => p.UserOrdinal)], row.Status,
                open == null ? null : new(open.Question, open.Text), outcome);
            nodes.Add(row.Task, new(task, row.Episode, row.Depth, row.WorkerOwned, history, row.Questions, row.Reserved, closing));
            byThread.Add(row.ChildThread, row.Task);
        }

        var published = ImmutableDictionary.CreateBuilder<Guid, TaskDelivery>();
        foreach (var d in items)
        {
            var node = nodes[d.Task];
            Require(d.Position == published.Count && d.Destination == (d.Kind is DeliveryKind.Start or DeliveryKind.Answer ?
                node.Link.ChildThreadId : node.Link.ParentThreadId));
            Require(d.Kind != DeliveryKind.Result || node.Task.Outcome != null);
            Require(d.Kind != DeliveryKind.Question || questions[d.Question!.Value].Text == d.Text);
            Require(!d.Requested || d.Destination == root && node.WorkerOwned && d.Kind is DeliveryKind.Result or DeliveryKind.Question);
            published.Add(d.Delivery, new(d.Delivery, d.Task, d.Destination, d.Position, d.Kind, d.Question, d.Text,
                d.Kind == DeliveryKind.Result ? node.Task.Outcome : null));
        }
        var consumed = ImmutableDictionary.CreateBuilder<Guid, DeliveryReceipt>();
        foreach (var r in receipts)
        {
            var run = runs[r.Run];
            Require(r.Admission == consumed.Count && run.DeliveryId == r.Delivery && run.ThreadId == r.Destination);
            consumed.Add(r.Delivery, new(published[r.Delivery], r.Run, run.Status, run.Failure));
        }
        Require(items.All(d => consumed.ContainsKey(d.Delivery) == (d.State == "Consumed")));
        var authorized = receipts.Where(x => x.Authorized).Select(x => x.Delivery).ToImmutableHashSet();
        var archive = ImmutableDictionary.CreateBuilder<Guid, AnswerRecord>();
        foreach (var a in answers)
        {
            var q = questions[a.Question];
            var original = consumed[a.QuestionDelivery].Delivery;
            var reply = published[a.AnswerDelivery];
            Require(q.State == "Answered" && authorized.Contains(a.QuestionDelivery) && original.Kind == DeliveryKind.Question &&
                original.TaskId == a.Task && original.QuestionId == q.Question && reply.TaskId == a.Task && reply.QuestionId == q.Question &&
                reply.Kind == DeliveryKind.Answer && runs[a.ParentRun].ThreadId == original.ToThreadId);
            archive.Add(q.Question, new(new(q.Question, q.Text), a.QuestionDelivery, a.ParentRun, a.CallId, reply));
        }
        Require(questions.Values.Count(x => x.State == "Answered") == archive.Count);
        var image = new TaskImage
        {
            Version = header.Version,
            Sequence = header.ChangeSequence,
            Policy = header.Policy,
            Paused = header.Paused,
            Wake = new(header.WakeCompletion, header.WakeClarification),
            NextPosition = header.NextPosition,
            Nodes = nodes.ToImmutable(),
            ByThread = byThread.ToImmutable(),
            CreationOrder = [.. tasks.Select(x => x.Task)],
            Attached = [.. tasks.Where(x => x.Attached).Select(x => x.Task)],
            Published = published.ToImmutable(),
            Pending = items.Where(x => x.State == "Pending").ToImmutableDictionary(x => x.Delivery, x => published[x.Delivery]),
            Retired = [.. items.Where(x => x.State == "Retired").Select(x => x.Delivery)],
            Requested = [.. items.Where(x => x.Requested).Select(x => x.Delivery)],
            Authorized = authorized,
            Answered = archive.ToImmutable(),
            Questions = questions.ToImmutableDictionary(x => x.Key, x => (x.Value.AskingRun, x.Value.CallId)),
            AdmissionOrder = [.. receipts.Select(x => x.Delivery)],
            Receipts = consumed.ToImmutable(),
            Owners = owners.ToImmutableDictionary(x => x.Owner.Run, x => new TaskOwner(x.Owner.Thread, x.Owner.OwnerNonce, x.Owner.Episode, x.Revision, x.Owner.AtQueueCap)),
            Holds = [.. owners.Where(x => x.Owner.EffectHold).Select(x => x.Owner.Run)],
            Stops = [.. owners.Where(x => x.Owner.StopRequested).Select(x => x.Owner.Run)],
            Recoveries = recovered.ToImmutableDictionary(x => x.Operation, x => x.ObservationDigest!),
            Clearances = cleared.ToImmutableDictionary(x => x.Operation, x => new TaskClearance(x.Run!.Value, x.ObservationDigest!))
        };
        foreach (var (threadId, snapshot) in threads)
        {
            var running = snapshot.Runs.Where(r => r.Status == RunStatus.Running).Select(r => (Guid?)r.Id).SingleOrDefault();
            Require(snapshot.Thread.ActiveRunId == running && (running == null ||
                image.Owners[running.Value].Revision == snapshot.Thread.Revision));
            if (threadId != root)
            {
                var node = image.Owner(threadId)!;
                Require(snapshot.PendingInputs.IsEmpty && (running.HasValue ?
                    node.Task.Status is DelegationStatus.Running or DelegationStatus.Cancelling :
                    node.Task.Status != DelegationStatus.Running));
                Require(node.Task.Outcome != null || node.Reserved);
            }
            foreach (var invocation in snapshot.Invocations.Where(c => c.Status == InvocationStatus.Uncertain))
                Require(image.Holds.Contains(invocation.RunId) || image.Clearances.Values.Any(c => c.RunId == invocation.RunId));
        }
        foreach (var node in image.Nodes.Values)
        {
            var link = node.Link;
            Require(image.Owners[link.ParentRunId].Episode == node.Episode && runs[link.ParentRunId].Status == RunStatus.Completed);
            Require(threads[link.ParentThreadId].Invocations.Any(c => c.RunId == link.ParentRunId &&
                c.Call.CallId == link.CallId && c.Status == InvocationStatus.Succeeded &&
                c.Call.Name == (link.Mode == DelegationMode.Linked ? LinkedPolicy.Delegate : LinkedPolicy.Detach)));
            Require(!image.Attached.Contains(link.TaskId) || link.ParentThreadId == root && !node.WorkerOwned && node.Task.Outcome == null);
        }
        return new(image, threads.ToImmutable());
    }
}
