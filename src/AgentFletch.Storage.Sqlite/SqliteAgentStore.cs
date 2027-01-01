using System.Text.Json;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AgentFletch.Storage.Sqlite;

/// <summary>Local file store. Use the same instance for all writes of one run.</summary>
public sealed partial class SqliteAgentStore : IHandoffStore
{
    private readonly DbContextOptions<ConversationDb> _options;
    private readonly string _directory;
    private readonly ConcurrentDictionary<Guid, FileStream> _owners = new();

    internal SqliteAgentStore(SqliteAgentStore source, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor)
    {
        _directory = source._directory;
        _options = new DbContextOptionsBuilder<ConversationDb>(source._options).AddInterceptors(interceptor).Options;
    }

    private SqliteAgentStore(string directory, string file)
    {
        _directory = directory;
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Pooling = false,
            ForeignKeys = true,
            Mode = SqliteOpenMode.ReadWrite
        };
        _options = new DbContextOptionsBuilder<ConversationDb>().UseSqlite(connection.ToString()).Options;
    }

    /// <summary>Open or migrate agentfletch.db in a private application-controlled local directory.</summary>
    public static Task<SqliteAgentStore> OpenAsync(string directory, CancellationToken cancellationToken = default)
        => OpenCoreAsync(directory, false, cancellationToken);

    /// <summary>Require an initialized local store before applying any pending migrations.</summary>
    public static Task<SqliteAgentStore> OpenExistingAsync(string directory, CancellationToken cancellationToken = default)
        => OpenCoreAsync(directory, true, cancellationToken);

    private static async Task<SqliteAgentStore> OpenCoreAsync(string directory, bool existing, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!existing)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory);
            else
                Directory.CreateDirectory(directory, fileMode | UnixFileMode.UserExecute);
        }
        CheckPrivate(directory, fileMode | UnixFileMode.UserExecute);

        var file = Path.Combine(directory, "agentfletch.db");
        if (new FileInfo(file).LinkTarget != null)
            throw new UnauthorizedAccessException("Database links are not supported.");
        if (!existing && !File.Exists(file))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = fileMode;
            try { using var created = new FileStream(file, options); }
            catch (IOException) when (File.Exists(file)) { } // Concurrent initialization.
        }
        CheckPrivate(file, fileMode);
        var store = new SqliteAgentStore(directory, file);
        using var db = new ConversationDb(store._options);
        await MigrateAsync(db, existing, cancellationToken);
        return store;
    }

    private static void CheckPrivate(string path, UnixFileMode allowed)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~allowed) != 0))
            throw new UnauthorizedAccessException("Use a private directory and database without links.");
    }

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken) =>
        CreateAsync(agentId, false, cancellationToken);

    public ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token) =>
        CreateAsync(agentId, true, token);

    private async ValueTask<AgentThread> CreateAsync(string agentId, bool marked, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        using var db = new ConversationDb(_options);
        using var transaction = agentId.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal)
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (transaction != null && marked) throw new InvalidOperationException("Ordinary chat required.");
        await RequireCurrentAsync(db, agentId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var row = new ThreadRow { Id = Guid.NewGuid(), AgentId = agentId, RootId = marked ? agentId : null, CreatedUtc = now, UpdatedUtc = now };
        db.Threads.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
        return row.Snapshot();
    }

    private static async Task<ThreadRow> FindAsync(ConversationDb db, Guid id, CancellationToken token) =>
        await db.Threads.SingleOrDefaultAsync(t => t.Id == id, token) ?? throw new KeyNotFoundException();

    public async ValueTask<ThreadSnapshot> ReadAsync(Guid threadId, CancellationToken cancellationToken)
    {
        using var db = new ConversationDb(_options);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await db.Database.OpenConnectionAsync(cancellationToken);
        using var read = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        db.Database.UseTransaction(read);
        var thread = await FindAsync(db, threadId, cancellationToken);
        var snapshot = await SnapshotAsync(db, thread, cancellationToken);
        read.Commit();
        return snapshot;
    }

    private static async Task<ThreadSnapshot> SnapshotAsync(ConversationDb db, ThreadRow thread, CancellationToken cancellationToken)
    {
        var threadId = thread.Id;
        var runs = db.Runs.AsNoTracking().Where(r => r.ThreadId == threadId);
        var history = await runs.OrderBy(r => r.Position).ToListAsync(cancellationToken);
        var messages = await db.Messages.AsNoTracking().Where(m => m.ThreadId == threadId)
            .OrderBy(m => m.Ordinal).ToListAsync(cancellationToken);
        var calls = await (from r in runs
                           join c in db.ToolInvocations.AsNoTracking() on r.Id equals c.RunId
                           orderby r.Position, c.Position
                           select c).ToListAsync(cancellationToken);
        var inputs = await db.QueuedInputs.Where(i => i.ThreadId == threadId && i.State == "Pending")
            .OrderBy(i => i.Position).ToListAsync(cancellationToken);
        HandoffState? state = null;
        if (thread.RootId == null && (history.Any(r => r.ContinuationOf != null) ||
            await db.Handoffs.AnyAsync(h => h.ThreadId == threadId, cancellationToken)))
            throw new InvalidDataException("Missing handoff root.");
        if (thread.RootId != null)
        {
            var rows = await db.Handoffs.AsNoTracking().Where(h => h.ThreadId == threadId)
                .ToDictionaryAsync(h => h.RunId, cancellationToken);
            ImmutableArray<HandoffChange> changes = [.. history.Where(r => rows.ContainsKey(r.Id)).Select(r =>
            {
                var h = rows[r.Id];
                return new HandoffChange(h.RunId, h.CallId, h.FromId, h.ToId, h.IsReturn,
                    JsonSerializer.Deserialize<ImmutableArray<long>>(h.Ordinals), h.RemainingSwitches, h.RemainingQueuedRuns);
            })];
            state = new(thread.RootId, changes, changes.Length > 0 && changes[^1].RunId == history[^1].Id ? changes[^1] : null);
        }
        var root = await db.TaskMembers.Where(m => m.Thread == threadId).Select(m => (Guid?)m.Root).SingleOrDefaultAsync(cancellationToken);
        var deliveries = await db.Receipts.Where(r => r.Destination == threadId).ToDictionaryAsync(r => r.Run, r => r.Delivery, cancellationToken);
        if (root != null && state != null)
            throw new InvalidDataException("Mixed thread markers.");
        var snapshot = new ThreadSnapshot(thread.Snapshot(), [.. messages.Select(Transcript.Read)], [.. history.Select(r => r.Snapshot() with { DeliveryId = deliveries.TryGetValue(r.Id, out var id) ? id : null })])
        {
            Handoffs = state,
            LinkedRootId = root,
            Invocations = [.. calls.Select(Transcript.Read)],
            PendingInputs = [.. inputs.Select(i => i.Snapshot())]
        };
        if (state != null)
            _ = new HandoffHistory(snapshot);
        return snapshot;
    }

    // This OS handle witnesses liveness across connections and processes. It is
    // independent of SQLite and survives cancellation until a terminal commit.
    private FileStream Acquire(Guid runId)
    {
        var path = Path.Combine(_directory, $"agentfletch-{runId:N}.lease");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new InvalidOperationException("Cannot establish exclusive ownership.", error); }
    }

    private static void Release(FileStream handle)
    {
        // Terminal run IDs cannot be reused. Cleanup failure after publication
        // leaves an empty file and must not turn success into a failed commit.
        handle.Dispose();
        try { File.Delete(handle.Name); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async ValueTask<AgentThread> StartRunAsync(Run run, long expectedRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.Input);
        cancellationToken.ThrowIfCancellationRequested();
        if (run.DeliveryId != null || run.ContinuationOf != null || run.Id == Guid.Empty || run.Status != RunStatus.Created || run.ModelCalls != 0 ||
            run.ToolCalls != 0 || run.Failure != null)
            throw new ArgumentException("Expected a new run.", nameof(run));

        return (await StartAsync(run.ThreadId, expectedRevision, run, null, null, cancellationToken))!.Lease;
    }

    public ValueTask<InputClaim?> StartNextAsync(Guid threadId, long revision, QueueModes modes,
        RunLimits limits, CancellationToken token) =>
        StartAsync(threadId, revision, null, modes, limits, token);

    public ValueTask<InputClaim?> TryStartContinuationAsync(Guid threadId, Guid sourceRunId,
        long expectedRevision, CancellationToken token) =>
        StartAsync(threadId, expectedRevision, null, null, null, token, sourceRunId);

    private async ValueTask<InputClaim?> StartAsync(Guid threadId, long expectedRevision, Run? run,
        QueueModes? modes, RunLimits? limits, CancellationToken cancellationToken, Guid? source = null)
    {
        using var db = new ConversationDb(_options);
        using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RequireInteractiveAsync(db, threadId, cancellationToken);
        var thread = await FindAsync(db, threadId, cancellationToken);
        if (await db.TaskMembers.AnyAsync(m => m.Thread == threadId, cancellationToken))
            throw new InvalidOperationException("Delegation admission required.");
        if (source.HasValue)
        {
            run = HandoffHistory.Start(await SnapshotAsync(db, thread, cancellationToken), source.Value);
            if (run == null)
                return null;
        }
        else if (thread.RootId != null && await db.Handoffs.AnyAsync(h =>
            h.ThreadId == threadId && !db.Runs.Any(r => r.ContinuationOf == h.RunId), cancellationToken))
            throw new InvalidOperationException("Reserved continuation.");
        if (thread.Revision != expectedRevision || thread.ActiveRunId != null)
            throw new InvalidOperationException("Stale revision or busy thread.");

        var ordinal = await NextOrdinalAsync(db, thread.Id, cancellationToken);
        ImmutableArray<AgentMessage> inputs;
        ImmutableArray<QueuedInput> remaining = [];
        if (source.HasValue)
        {
            inputs = [];
        }
        else if (run == null)
        {
            var batch = Claim(db, threadId, modes!, false, limits!, out remaining);
            if (batch.IsEmpty)
                return null;
            run = new(Guid.NewGuid(), threadId, batch[0].Text, RunStatus.Running);
            inputs = InputQueue.Messages(batch, run, ordinal);
        }
        else
        {
            if (await Pending(db, threadId).AnyAsync(cancellationToken) ||
                await db.Runs.AnyAsync(r => r.Id == run.Id, cancellationToken))
                throw new InvalidOperationException("Pending inputs or reused run ID.");
            run = run with { Status = RunStatus.Running };
            inputs = [new(thread.Id, run.Id, ordinal, DateTimeOffset.UtcNow,
                MessageRole.User, [new TextBlock(run.Input)])];
        }
        return await CommitStartAsync(db, transaction, thread, run!, inputs, remaining,
            inputs.IsEmpty ? DateTimeOffset.UtcNow : inputs[0].CreatedUtc, cancellationToken);
    }

    // The caller holds the write transaction and has checked ownership, revision
    // and eligibility. Any staged admission receipt shares this lease commit.
    internal async ValueTask<InputClaim> CommitStartAsync(ConversationDb db, IDbContextTransaction transaction,
        ThreadRow thread, Run run, ImmutableArray<AgentMessage> inputs, ImmutableArray<QueuedInput> remaining,
        DateTimeOffset started, CancellationToken cancellationToken)
    {
        var threadId = thread.Id;
        await RequireCurrentAsync(db, thread.AgentId, cancellationToken);
        thread.ActiveRunId = run.Id;
        thread.Revision = checked(thread.Revision + 1);
        thread.UpdatedUtc = started;
        db.Runs.Add(new RunRow
        {
            Id = run.Id,
            ThreadId = thread.Id,
            Position = checked((await db.Runs.Where(r => r.ThreadId == threadId)
                .MaxAsync(r => (long?)r.Position, cancellationToken) ?? -1) + 1),
            ContinuationOf = run.ContinuationOf,
            Input = run.Input,
            Status = RunStatus.Running,
            Revision = thread.Revision,
            StartedUtc = thread.UpdatedUtc
        });
        db.Messages.AddRange(inputs.Select(Transcript.Write));
        await db.SaveChangesAsync(cancellationToken);
        var handle = Acquire(run.Id);
        if (!_owners.TryAdd(run.Id, handle))
        {
            handle.Dispose();
            throw new InvalidOperationException("Run already owned.");
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch
        {
            _owners.TryRemove(run.Id, out _);
            handle.Dispose();
            throw;
        }
        return new(thread.Snapshot(), run, inputs, remaining);
    }

    private static IOrderedQueryable<InputRow> Pending(ConversationDb db, Guid threadId) =>
        db.QueuedInputs.Where(i => i.ThreadId == threadId && i.State == "Pending").OrderBy(i => i.Position);

    private static ImmutableArray<QueuedInput> Claim(ConversationDb db, Guid threadId, QueueModes modes,
        bool steeringOnly, RunLimits limits, out ImmutableArray<QueuedInput> remaining)
    {
        var rows = Pending(db, threadId).ToList();
        var batch = InputQueue.Select([.. rows.Select(i => i.Snapshot())], modes, steeringOnly, limits);
        var positions = batch.Select(i => i.Position).ToHashSet();
        foreach (var row in rows.Where(i => positions.Contains(i.Position)))
            row.State = "Claimed";
        remaining = [.. rows.Where(i => i.State == "Pending").Select(i => i.Snapshot())];
        return batch;
    }

    public ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, CancellationToken token) =>
        EnqueueAsync(threadId, agentId, kind, text, commandId, limits, null, token);

    public async ValueTask<QueuedInput> EnqueueAsync(Guid threadId, string agentId, QueuedInputKind kind,
        string text, string? commandId, RunLimits limits, QueueCondition? condition, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        using var transaction = await db.Database.BeginTransactionAsync(token);
        await RequireInteractiveAsync(db, threadId, token);
        var thread = await FindAsync(db, threadId, token);
        await RequireCurrentAsync(db, thread.AgentId, token);
        if (thread.AgentId != agentId || thread.ActiveRunId == null)
            throw new InvalidOperationException("Expected an active thread for this agent.");
        var last = await db.QueuedInputs.Where(i => i.ThreadId == threadId).MaxAsync(i => (long?)i.Position, token);
        var item = new QueuedInput(checked((last ?? -1) + 1), kind, text, commandId);
        var pending = await Pending(db, threadId).ToListAsync(token);
        ImmutableArray<QueuedInput> snapshot = [.. pending.Select(i => i.Snapshot())];
        condition?.Check(thread.Snapshot(), snapshot);
        InputQueue.CheckAppend(snapshot, item, limits);
        var stamp = await MarkQueueAsync(db, thread.Snapshot(), "Enqueue", new { snapshot, item }, token);
        db.QueuedInputs.Add(new InputRow
        {
            ThreadId = threadId,
            Position = item.Position,
            Kind = kind,
            Text = text,
            CommandId = commandId,
            State = "Pending"
        });
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        await CommitCheckpointAsync(transaction, stamp);
        return item;
    }

    public ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, CancellationToken token) =>
        ClearQueueAsync(threadId, null, token);

    public async ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId, QueueCondition? condition, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        using var transaction = await db.Database.BeginTransactionAsync(token);
        await RequireInteractiveAsync(db, threadId, token);
        var thread = await FindAsync(db, threadId, token);
        var rows = await Pending(db, threadId).ToListAsync(token);
        ImmutableArray<QueuedInput> snapshot = [.. rows.Select(i => i.Snapshot())];
        condition?.Check(thread.Snapshot(), snapshot);
        var stamp = await MarkQueueAsync(db, thread.Snapshot(), "Clear", snapshot, token);
        foreach (var row in rows)
            row.State = "Cleared";
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        await CommitCheckpointAsync(transaction, stamp);
        return snapshot;
    }

    public async ValueTask<InputClaim?> SteerAsync(Run run, long revision, AgentMessage? final,
        QueueMode mode, RunLimits limits, CancellationToken token)
    {
        ImmutableArray<AgentMessage> inputs = [];
        ImmutableArray<QueuedInput> remaining = [];
        var lease = await UpdateAsync(run.ThreadId, run.Id, revision, false, (db, row, calls, ordinal) =>
        {
            var batch = Claim(db, run.ThreadId, new(mode), true, limits, out remaining);
            if (batch.IsEmpty)
                return;
            InputQueue.CheckBoundary(run, final, calls.Any(c => c.Result == null));
            Apply(db, row, calls, ordinal, CheckpointRun(db, run), final == null ? [] : [final]);
            inputs = InputQueue.Messages(batch, run, ordinal + (final == null ? 0 : 1));
            db.Messages.AddRange(inputs.Select(Transcript.Write));
        }, token, () => inputs.IsEmpty);
        return inputs.IsEmpty ? null : new(lease, run, inputs, remaining);
    }

    private static Task<long> NextOrdinalAsync(ConversationDb db, Guid threadId, CancellationToken token) =>
        db.Messages.LongCountAsync(m => m.ThreadId == threadId, token);

    public ValueTask<AgentThread> BeginToolAsync(Guid threadId, Guid runId, long expectedRevision,
        string callId, CancellationToken cancellationToken) =>
        UpdateAsync(threadId, runId, expectedRevision, false, (db, row, calls, ordinal) =>
        {
            var next = calls.FirstOrDefault(c => c.Result is null);
            if (next == null || next.Status != InvocationStatus.Pending || next.CallId != callId)
                throw new InvalidOperationException("Expected the next pending call.");
            if (db.TaskRuns.Local.Any(r => r.Run == runId && r.StopRequested))
                throw new DispatchStoppedException();
            next.StartedUtc = DateTimeOffset.UtcNow;
            next.Status = InvocationStatus.Executing;
        }, cancellationToken);

    public ValueTask<AgentThread> CommitAsync(Run run, long expectedRevision,
        ImmutableArray<AgentMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.IsDefault)
            throw new ArgumentException("Expected initialized messages.", nameof(messages));
        return UpdateAsync(run.ThreadId, run.Id, expectedRevision, false,
            (db, row, calls, ordinal) =>
            {
                Apply(db, row, calls, ordinal, CheckpointRun(db, run), messages);
            }, cancellationToken);
    }

    private static Run CheckpointRun(ConversationDb db, Run run)
    {
        if (!db.TaskRuns.Local.Any(r => r.Run == run.Id))
            return run;
        if (run.Status != RunStatus.Running || db.Receipts.Where(r => r.Run == run.Id).Select(r => (Guid?)r.Delivery).SingleOrDefault() != run.DeliveryId)
            throw new InvalidOperationException("Delegation settlement required.");
        return run with { DeliveryId = null };
    }

    /// <summary>Only after stopping the original process and settling or safely
    /// quarantining all external work. Never invokes a tool or resumes the run.</summary>
    public ValueTask<AgentThread> RecoverInterruptedRunAsync(Guid threadId, Guid runId,
        long expectedRevision, CancellationToken cancellationToken) =>
        UpdateAsync(threadId, runId, expectedRevision, true, (db, row, calls, ordinal) =>
        {
            var unresolved = calls.Where(c => c.Result == null).Select(c => new ToolResultBlock(
                c.CallId, c.Name, c.Status == InvocationStatus.Executing
                    ? "Interrupted. External outcome unknown. Do not retry."
                    : "Interrupted before execution.", true)).ToArray();
            Apply(db, row, calls, ordinal, row.Snapshot() with { Status = RunStatus.Interrupted },
                unresolved.Length == 0 ? [] : [new(threadId, runId, ordinal, DateTimeOffset.UtcNow,
                    MessageRole.Tool, unresolved)]);
        }, cancellationToken);

    public async ValueTask<AgentThread?> TryCommitHandoffAsync(Run completed, long expectedRevision,
        HandoffChange change, CancellationToken token)
    {
        var result = await UpdateAsync(completed.ThreadId, completed.Id, expectedRevision, false,
            (db, row, calls, ordinal) => Apply(db, row, calls, ordinal, completed, []), token,
            handoff: (completed, change));
        return result.Revision == expectedRevision ? null : result;
    }

    private async ValueTask<AgentThread> UpdateAsync(Guid threadId, Guid runId, long revision, bool recovery,
        Action<ConversationDb, RunRow, List<InvocationRow>, long> update, CancellationToken token, Func<bool>? unchanged = null,
        (Run Run, HandoffChange Change)? handoff = null)
    {
        using var db = new ConversationDb(_options);
        using var transaction = await db.Database.BeginTransactionAsync(token);
        var thread = await FindAsync(db, threadId, token);
        if (thread.Revision != revision || thread.ActiveRunId != runId || (!recovery && !_owners.ContainsKey(runId)))
            throw new InvalidOperationException("Stale revision or missing lease.");

        var task = await db.TaskRuns.SingleOrDefaultAsync(r => r.Run == runId, token);
        if (task != null)
        {
            if (recovery || handoff != null)
                throw new InvalidOperationException("Delegation settlement required.");
            RequireOwner(task);
        }
        using var exclusive = recovery ? Acquire(runId) : null;
        var row = await db.Runs.SingleAsync(r => r.Id == runId && r.ThreadId == threadId &&
            r.Status == RunStatus.Running && r.Revision == revision, token);
        var calls = await db.ToolInvocations.Where(c => c.RunId == runId).OrderBy(c => c.Position).ToListAsync(token);
        if (handoff is { } request)
        {
            var snapshot = await SnapshotAsync(db, thread, token);
            if (!snapshot.PendingInputs.IsEmpty)
                return thread.Snapshot();
            var change = request.Change;
            var next = HandoffHistory.Publish(snapshot with
            {
                Thread = snapshot.Thread with { ActiveRunId = null },
                Runs = snapshot.Runs.SetItem(snapshot.Runs.Length - 1, request.Run)
            }, change);
            thread.AgentId = next.Thread.AgentId;
            db.Handoffs.Add(new HandoffRow
            {
                ThreadId = threadId,
                RunId = runId,
                CallId = change.CallId,
                FromId = change.FromId,
                ToId = change.ToId,
                IsReturn = change.IsReturn,
                Ordinals = JsonSerializer.Serialize(change.SharedUserOrdinals),
                RemainingSwitches = change.RemainingSwitches,
                RemainingQueuedRuns = change.RemainingQueuedRuns
            });
        }
        update(db, row, calls, await NextOrdinalAsync(db, threadId, token));
        if (unchanged?.Invoke() == true)
            return thread.Snapshot();
        thread.Revision = row.Revision = checked(revision + 1);
        thread.UpdatedUtc = DateTimeOffset.UtcNow;
        if (row.Status != RunStatus.Running)
        {
            row.EndedUtc = thread.UpdatedUtc;
            thread.ActiveRunId = null;
        }
        StampRow? stamp = null;
        if (task != null)
        {
            task.EffectHold |= calls.Any(c => c.Status == InvocationStatus.Uncertain);
            var kind = calls.Any(c => c.Status == InvocationStatus.Executing) ? "Executing" :
                unchanged != null ? "Steer" : "Checkpoint";
            stamp = await MarkAsync(db, task.Root, kind, new
            {
                revision,
                task.OwnerNonce,
                task.EffectHold,
                row,
                calls,
                Messages = db.Messages.Local.OrderBy(m => m.Ordinal).ToArray(),
                Queue = db.QueuedInputs.Local.OrderBy(i => i.Position).ToArray()
            }, token, runId, row.Revision);
        }
        // Both original revision and active run ID participate in EF's UPDATE predicate.
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        await CommitCheckpointAsync(transaction, stamp);
        if (thread.ActiveRunId == null)
        {
            if (_owners.TryRemove(runId, out var handle))
                Release(handle);
            else if (exclusive != null)
                Release(exclusive);
        }
        return thread.Snapshot();
    }

    private static void Apply(ConversationDb db, RunRow row, List<InvocationRow> calls, long ordinal,
        Run run, ImmutableArray<AgentMessage> messages)
    {
        if (run.DeliveryId != null || run.ContinuationOf != row.ContinuationOf || run.Input != row.Input || run.ModelCalls < row.ModelCalls || run.ToolCalls < row.ToolCalls ||
            !Enum.IsDefined(run.Status) || run.Status == RunStatus.Created ||
            (run.Failure is { } failure && (!Enum.IsDefined(failure) || run.Status != RunStatus.Failed)))
            throw new ArgumentException("Invalid run update.", nameof(run));

        var index = calls.TakeWhile(c => c.Result != null).Count();
        var ids = calls.Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message == null || message.ThreadId != row.ThreadId || message.RunId != row.Id ||
                message.Ordinal != ordinal++ || message.Role == MessageRole.User)
                throw new ArgumentException("Expected consecutive output for this run.", nameof(messages));
            if (message.Role == MessageRole.Assistant && index != calls.Count)
                throw new ArgumentException("Missing tool result.", nameof(messages));
            foreach (var call in message.Content.OfType<ToolCallBlock>())
            {
                if (!ids.Add(call.CallId))
                    throw new ArgumentException("Repeated call.", nameof(messages));
                var item = new InvocationRow
                {
                    RunId = run.Id,
                    CallId = call.CallId,
                    Name = call.Name,
                    Position = calls.Count,
                    Arguments = call.Arguments.GetRawText(),
                    RequestedUtc = message.CreatedUtc,
                    Status = InvocationStatus.Pending
                };
                calls.Add(item);
                db.ToolInvocations.Add(item);
            }
            foreach (var result in message.Content.OfType<ToolResultBlock>())
            {
                if (index == calls.Count || calls[index].CallId != result.CallId || calls[index].Name != result.Name)
                    throw new ArgumentException("Unexpected result.", nameof(messages));
                var item = calls[index++];
                item.Status = (item.Status, result.IsError) switch
                {
                    (InvocationStatus.Pending, true) => InvocationStatus.Rejected,
                    (InvocationStatus.Executing, false) => InvocationStatus.Succeeded,
                    (InvocationStatus.Executing, true) => InvocationStatus.Uncertain,
                    _ => throw new ArgumentException("Tool did not execute.", nameof(messages))
                };
                item.Result = Transcript.EncodeResult(result);
                item.EndedUtc = message.CreatedUtc;
            }
            db.Messages.Add(Transcript.Write(message));
        }
        if (calls.Count != run.ToolCalls || (run.Status != RunStatus.Running && index != calls.Count))
            throw new ArgumentException("Invalid checkpoint.", nameof(run));
        row.ModelCalls = run.ModelCalls;
        row.ToolCalls = run.ToolCalls;
        row.Status = run.Status;
        row.Failure = run.Failure;
    }
}
