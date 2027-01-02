using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

[assembly: InternalsVisibleTo("AgentFletch.Scheduling.Sqlite")]

namespace AgentFletch;

/// <summary>Runs one bounded turn at a time per conversation.</summary>
public sealed partial class AgentRunner(IAgentStore store)
{
    private readonly IAgentStore _store = store ?? throw new ArgumentNullException(nameof(store));

    private readonly HandoffPolicy? _policy;
    private IHandoffStore Handoffs => (IHandoffStore)_store;

    public AgentRunner(IHandoffStore store, AgentRegistry registry, IEnumerable<HandoffRoute> routes,
        int maxDepth = 1, int maxSwitchesPerEpisode = 8) : this(store)
    {
        _policy = new(registry, routes, maxDepth, maxSwitchesPerEpisode);
    }

    private HandoffHistory? Validate(ThreadSnapshot snapshot, AgentDefinition? agent = null)
    {
        if (agent != null && agent.Id.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal) &&
            (_policy != null || agent.LinkedOnly != (_linked != null) || agent.RevisionStore == null || !_store.OwnsRevisions(agent.RevisionStore)))
            throw new InvalidOperationException("Expected a matching resolved agent revision.");
        if (_linked != null && snapshot.LinkedRootId != null)
        {
            if (snapshot.Handoffs != null || snapshot.LinkedRootId != snapshot.Thread.Id || agent != null &&
                agent != _linked.Registry.Get(snapshot.Thread.AgentId).Definition)
                throw new InvalidOperationException("Expected registered root owner.");
            _ = Tree(snapshot.Thread.Id);
            return null;
        }
        if (snapshot.LinkedRootId != null || _linked != null && !_handoffRoots.ContainsKey(snapshot.Thread.Id) ||
            (snapshot.Handoffs is null) != (_policy is null) ||
            agent != null && snapshot.Thread.AgentId != agent.Id)
            throw new InvalidOperationException("Incompatible thread or owner.");
        return _policy?.Validate(snapshot, agent ?? _policy.Registry.Get(snapshot.Thread.AgentId).Definition);
    }

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (_linked != null)
            return CreateRootAsync(agentId, cancellationToken);
        if (_policy != null)
            return Handoffs.CreateHandoffThreadAsync(_policy.Registry.Get(agentId).Definition.Id, cancellationToken);
        return _store.CreateThreadAsync(agentId, cancellationToken);
    }

    /// <summary>Cancellation before acceptance throws. After acceptance, cancellation
    /// or early disposal requests cooperative shutdown of the owned run. A consumer
    /// that keeps reading receives one RunEnded per run, including serial queued continuations.</summary>
    public IAsyncEnumerable<AgentEvent> StreamAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default) =>
        StreamAsync(agent, threadId, input, cancellationToken, default);

    /// <summary>Admission cancellation applies only through the initial store commit.
    /// The episode and queued continuations belong to the host after that point.</summary>
    public IAsyncEnumerable<AgentEvent> StreamAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken, CancellationToken admissionToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        InputQueue.Validate(input, agent.Limits);
        cancellationToken.ThrowIfCancellationRequested();
        return EpisodeAsync(agent, threadId, input, cancellationToken, admissionToken);
    }

    private IQueuedAgentStore Queue => _store as IQueuedAgentStore ??
        throw new NotSupportedException("Store does not support queued inputs.");

    private volatile QueueModes _modes = new();
    public QueueModes Modes
    {
        get => _modes;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!Enum.IsDefined(value.Steering) || !Enum.IsDefined(value.FollowUp))
                throw new ArgumentOutOfRangeException(nameof(value));
            _modes = value;
        }
    }

    public async ValueTask<QueuedInput> EnqueueAsync(AgentDefinition agent, Guid threadId,
        QueuedInputKind kind, string input, string? commandId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var queue = Queue;
        var snapshot = await _store.ReadAsync(threadId, cancellationToken);
        var history = Validate(snapshot, agent);
        await agent.RequireCurrentReadScopeAsync(cancellationToken);
        if (history == null && _linked == null)
            return await queue.EnqueueAsync(threadId, agent.Id, kind, input, commandId, agent.Limits, cancellationToken);
        ValueTask<QueuedInput> Write() => queue.EnqueueAsync(threadId, agent.Id, kind, input, commandId, agent.Limits,
            new(snapshot.Thread, snapshot.PendingInputs), cancellationToken);
        return snapshot.LinkedRootId is Guid root && _store is IPersistentTaskStore
            ? await Tree(root).ChangeQueueAsync(Write, cancellationToken) : await Write();
    }

    public async ValueTask<ImmutableArray<QueuedInput>> ClearQueueAsync(Guid threadId,
        CancellationToken cancellationToken = default)
    {
        var queue = Queue;
        var snapshot = await _store.ReadAsync(threadId, cancellationToken);
        if (Validate(snapshot) == null && _linked == null)
            return await queue.ClearQueueAsync(threadId, cancellationToken);
        ValueTask<ImmutableArray<QueuedInput>> Write() =>
            queue.ClearQueueAsync(threadId, new(snapshot.Thread, snapshot.PendingInputs), cancellationToken);
        return snapshot.LinkedRootId is Guid root && _store is IPersistentTaskStore
            ? await Tree(root).ChangeQueueAsync(Write, cancellationToken) : await Write();
    }

    /// <summary>Explicitly start pending work on an idle thread after reconciliation.</summary>
    public IAsyncEnumerable<AgentEvent> DrainAsync(AgentDefinition agent, Guid threadId,
        CancellationToken cancellationToken = default) =>
        DrainAsync(agent, threadId, cancellationToken, default);

    /// <summary>Admission cancellation applies only through the first queue claim.
    /// Committed work and subsequent claims belong to the host.</summary>
    public IAsyncEnumerable<AgentEvent> DrainAsync(AgentDefinition agent, Guid threadId,
        CancellationToken cancellationToken, CancellationToken admissionToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _ = Queue;
        return EpisodeAsync(agent, threadId, null, cancellationToken, admissionToken);
    }

    /// <summary>Explicitly consume a reserved handoff. Already admitted sources yield no events.</summary>
    public IAsyncEnumerable<AgentEvent> ResumeHandoffAsync(Guid threadId, Guid sourceRunId,
        CancellationToken cancellationToken = default) =>
        ResumeHandoffAsync(threadId, sourceRunId, cancellationToken, default);

    /// <summary>Admission cancellation applies only through the first reservation claim.
    /// Any subsequent transfers belong to the accepted episode.</summary>
    public IAsyncEnumerable<AgentEvent> ResumeHandoffAsync(Guid threadId, Guid sourceRunId,
        CancellationToken cancellationToken, CancellationToken admissionToken) =>
        _policy == null ? throw new InvalidOperationException("Handoff runner required.") :
            EpisodeAsync(null, threadId, null, cancellationToken, admissionToken, resume: sourceRunId);

    private sealed class Turn(HandoffHistory? history)
    {
        public HandoffHistory? History { get; } = history;
        public (Guid Schedule, Guid Occurrence)? Wake { get; init; }
        public string? HostInput { get; init; }
        public Func<string?, bool>? HostAllows { get; init; }
        public Func<bool>? HostExpired { get; init; }
        public LinkedTurn? Linked { get; set; }
        public HandoffChange? Proposal { get; set; }
    }

    // Host-only roots have no queued user inputs. Only the transaction winner
    // receives a claim. Observing a receipt must never enter StreamCoreAsync.
    internal async IAsyncEnumerable<AgentEvent> StreamHostAsync(AgentDefinition agent, ThreadSnapshot snapshot,
        string input, Func<Run, Task<InputClaim?>> reserve, Func<string?, bool> allows, Func<bool> expired,
        (Guid Schedule, Guid Occurrence) wake,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (_policy != null || _linked != null || agent.RevisionStore != null)
            throw new InvalidOperationException("Dedicated host root required.");
        ArgumentNullException.ThrowIfNull(allows);
        ArgumentNullException.ThrowIfNull(expired);
        Validate(snapshot, agent);
        InputQueue.Validate(input, agent.Limits);
        token.ThrowIfCancellationRequested();
        var turn = new Turn(null) { HostInput = input, HostAllows = allows, HostExpired = expired, Wake = wake };
        var claim = await reserve(new Run(Guid.NewGuid(), snapshot.Thread.Id, input, RunStatus.Created));
        if (claim != null)
            await foreach (var item in StreamCoreAsync(agent, snapshot, claim, false, turn, token))
                yield return item;
    }

    private async IAsyncEnumerable<AgentEvent> EpisodeAsync(AgentDefinition? agent, Guid threadId,
        string? input, [EnumeratorCancellation] CancellationToken token, CancellationToken admissionToken = default,
        Guid? resume = null, Guid? delivery = null, object? generation = null, bool readyOnly = false)
    {
        token.ThrowIfCancellationRequested();
        Guid? previous = null;
        Guid? episode = null;
        if (delivery != null)
            _ = Tree(threadId, delivery);
        int switches = _policy?.Switches ?? 0;
        int queued = agent?.Limits.MaxQueuedRuns ?? int.MaxValue;
        while (true)
        {
            using var admission = previous == null && admissionToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(token, admissionToken) : null;
            var startToken = admission?.Token ?? token;
            var readToken = previous == null || resume != null ? startToken : CancellationToken.None;
            var snapshot = await _store.ReadAsync(threadId, readToken);
            if (resume is Guid source)
            {
                if (snapshot.Handoffs == null || _linked != null && !_handoffRoots.ContainsKey(threadId))
                    throw new InvalidOperationException("Expected handoff thread.");
                if (snapshot.Runs.Any(r => r.ContinuationOf == source))
                {
                    if (previous != null)
                        throw new InvalidOperationException("Another consumer admitted the recipient.");
                    yield break;
                }
                if (snapshot.Handoffs.Pending is not { } pending || pending.RunId != source)
                    throw new InvalidOperationException("Missing reservation.");
                agent = _policy!.Registry.Get(snapshot.Thread.AgentId).Definition;
                switches = Math.Min(switches, pending.RemainingSwitches);
                queued = Math.Min(agent.Limits.MaxQueuedRuns, pending.RemainingQueuedRuns);
            }
            else if (previous != null && (snapshot.Runs[^1].Id != previous || snapshot.PendingInputs.IsEmpty ||
                token.IsCancellationRequested))
                yield break;

            Turn turn;
            InputClaim claim;
            AgentDefinition effective;
            bool fromQueue;
            if (_linked != null && snapshot.LinkedRootId != null)
            {
                Validate(snapshot, agent);
                var rootOwner = _linked.Registry.Get(snapshot.Thread.AgentId).Definition;
                if (rootOwner.RevisionAuthorized != null && !await rootOwner.RevisionAuthorized(startToken))
                {
                    if (previous != null) yield break;
                    throw new InvalidOperationException("Agent revision unavailable.");
                }
                fromQueue = input == null && delivery == null;
                if (fromQueue)
                    queued--;
                var tree = Tree(threadId);
                var linked = await tree.DecideAsync(() => tree.Admit(agent, input, delivery, snapshot.Thread.Revision,
                    episode, Modes, queued == 0, startToken, generation, readyOnly), startToken, delivery);
                if (linked == null)
                    yield break;
                turn = new(null) { Linked = linked };
                episode = linked.Episode;
                effective = linked.Agent;
                claim = linked.Claim;
                snapshot = linked.Snapshot;
            }
            else
            {
                if (agent == null)
                    throw new InvalidOperationException("Missing owner.");
                turn = new Turn(Validate(snapshot, agent));
                await agent.RequireCurrentReadScopeAsync(startToken);
                fromQueue = input == null && resume == null;
                if (fromQueue)
                    queued--;
                effective = _policy?.Configure(agent, turn.History!, switches, queued,
                    proposal => turn.Proposal = proposal) ?? agent;

                if (resume != null)
                {
                    var next = await Handoffs.TryStartContinuationAsync(threadId, resume.Value, snapshot.Thread.Revision, startToken);
                    if (next == null)
                    {
                        if (previous != null)
                            throw new InvalidOperationException("Another consumer admitted the recipient.");
                        yield break;
                    }
                    claim = next;
                    resume = null;
                }
                else if (input != null)
                {
                    var created = new Run(Guid.NewGuid(), threadId, input, RunStatus.Created);
                    var lease = await _store.StartRunAsync(created, snapshot.Thread.Revision, startToken);
                    claim = new(lease, created with { Status = RunStatus.Running },
                        [new(threadId, created.Id, snapshot.Messages.Length, DateTimeOffset.UtcNow,
                            MessageRole.User, [new TextBlock(input)])], []);
                }
                else
                {
                    InputClaim? next;
                    try
                    {
                        next = await Queue.StartNextAsync(threadId, snapshot.Thread.Revision, Modes, agent.Limits, startToken);
                    }
                    catch (OperationCanceledException) when (previous != null && token.IsCancellationRequested)
                    {
                        yield break;
                    }
                    if (next == null)
                        yield break;
                    claim = next;
                }
            }

            bool completed = false;
            try
            {
                await foreach (var item in StreamCoreAsync(effective, snapshot, claim, fromQueue, turn, token))
                {
                    if (item is RunEnded ended)
                    {
                        completed = ended.Result.Run.Status == RunStatus.Completed;
                        resume = ended.Result.Handoff?.RunId;
                    }
                    yield return item;
                }
            }
            finally
            {
                if (turn.Linked is { } executor)
                    await executor.Tree.EndStreamAsync(executor);
            }
            // A reserved continuation is not a queued human input.
            if (delivery != null || turn.Linked?.Control != null || resume == null && (!completed || token.IsCancellationRequested || queued == 0 ||
                _store is not IQueuedAgentStore))
                yield break;
            previous = claim.Run.Id;
            input = null;
        }
    }

    private static QueueChanged Changed(InputClaim claim) => new(claim.Run.Id,
        [.. claim.Remaining.Where(i => i.Kind == QueuedInputKind.Steering).Select(i => i.Text)],
        [.. claim.Remaining.Where(i => i.Kind == QueuedInputKind.FollowUp).Select(i => i.Text)]);

    private async IAsyncEnumerable<AgentEvent> StreamCoreAsync(AgentDefinition agent, ThreadSnapshot snapshot,
        InputClaim claim, bool queued, Turn turn, [EnumeratorCancellation] CancellationToken token)
    {
        var run = claim.Run;
        var lease = claim.Lease;
        // A host admission owns a single tighter clock, including commit latency.
        using var deadline = turn.HostExpired == null ? new CancellationTokenSource(agent.Limits.Timeout) : null;
        var timeout = deadline?.Token ?? CancellationToken.None;
        using var watching = turn.Linked != null && _store is IPersistentTaskStore ? new CancellationTokenSource() : null;
        var observer = watching == null ? Task.CompletedTask :
            turn.Linked!.Tree.WatchStopAsync(turn.Linked, token, watching.Token);
        using var cancellation = _store is not IPersistentTaskStore && turn.Linked is { } owned
            ? token.Register(() => owned.Tree.CancelRun(owned)) : default;
        using var stop = turn.Linked == null
            ? CancellationTokenSource.CreateLinkedTokenSource(token, timeout)
            : CancellationTokenSource.CreateLinkedTokenSource(token, timeout, turn.Linked.Stop.Token);
        var events = Channel.CreateBounded<AgentEvent>(1);
        List<AgentEvent> settlement = [];
        Task<RunResult>? execution = null;
        bool drained = false;
        try
        {
            yield return new RunStarted(run);
            if (queued)
            {
                yield return Changed(claim);
                foreach (var message in claim.Inputs)
                    yield return new MessageEnded(message);
            }
            if (!stop.IsCancellationRequested)
                yield return new MessageStarted(run.Id, MessageRole.Assistant);

            execution = ExecuteAsync(agent, snapshot, claim, turn, events.Writer, settlement, stop.Token, timeout);
            // Keep draining after caller cancellation so the committed outcome is observable.
            await foreach (var item in events.Reader.ReadAllAsync())
                yield return item;

            drained = true;
        }
        finally
        {
            try
            {
                if (execution is null)
                {
                    // Disposed at a lifecycle event, before dispatch.
                    if (turn.Linked is { } linked)
                        await linked.Tree.DecideAsync(() => linked.Tree.Finish(linked, run with { Status = RunStatus.Cancelled }, lease.Revision, null), owner: linked);
                    else
                        await _store.CommitAsync(run with { Status = RunStatus.Cancelled }, lease.Revision, [], CancellationToken.None);
                }
                else if (!drained)
                {
                    try
                    {
                        if (turn.Linked is { } ownedRun)
                            await ownedRun.Tree.CancelAsync(ownedRun);
                        await stop.CancelAsync();
                    }
                    finally
                    {
                        await execution;
                    }
                }
            }
            finally
            {
                watching?.Cancel();
                try { await observer; }
                catch
                {
                    if (execution != null)
                        await execution;
                    throw;
                }
            }
        }

        var result = await execution;
        foreach (var item in settlement)
            yield return item;
        foreach (var rejection in result.Rejections)
            yield return rejection;
        if (result.Run.Status == RunStatus.Completed && result.Handoff == null && turn.Linked?.Control == null)
            yield return new MessageEnded(result.Messages[^1]) { Usage = result.Usage };
        if (result.Run.Failure is { } failure)
            yield return new RunError(run.Id, failure);
        yield return new RunEnded(result);
    }

    private async Task<RunResult> ExecuteAsync(AgentDefinition agent, ThreadSnapshot snapshot, InputClaim claim, Turn turn,
        ChannelWriter<AgentEvent> events, List<AgentEvent> settlement,
        CancellationToken stop, CancellationToken deadline)
    {
        var trace = agent.Middleware.Telemetry is { } sink ? new RunTelemetryMiddleware.Trace(sink) : null;
        var lease = claim.Lease;
        var run = claim.Run;
        List<AgentMessage> current = [.. claim.Inputs];
        DeferredCalls? session = null;
        List<AgentMessage> output = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        var remaining = agent.Limits.MaxResponseChars;
        AssistantResponse? response = null;
        List<ToolRejected> rejected = [];
        AgentMessage? final = null;
        HandoffChange? requested = null;
        var identities = turn.HostInput != null || run.ContinuationOf != null || run.DeliveryId != null
            ? [new RunContext(run.ThreadId, run.Id, run.Input) { IsHostInitiated = turn.HostInput != null, ContinuationOf = run.ContinuationOf, DeliveryId = run.DeliveryId }]
            : Identities(claim);
        var scope = new MiddlewareScope(stop);
        bool structured = agent.Discovery != null || agent.Middleware.ToolErrors != null || agent.Middleware.ToolPolicy != null;
        var guard = agent.Middleware.SensitiveData;
        var loops = agent.Middleware.LoopDetection is { } policy ? new LoopDetectionMiddleware.Tracker(policy) : null;
        bool retrying = false;
        try
        {
            await AuthorizeAsync();
            if (agent.LinkedOnly && !await agent.RevisionAuthorized!(stop))
                Fail(RunFailure.Rejected);
            if (run.DeliveryId is Guid delivery && run.Status == RunStatus.Running && !stop.IsCancellationRequested)
                agent = await turn.Linked!.Tree.DecideAsync(() => turn.Linked.Tree.RecordAuthorization(delivery, turn.Linked), owner: turn.Linked);

            if (agent.Discovery != null && run.Status == RunStatus.Running)
            {
                session = new DeferredCalls(agent.Discovery);
            }
            // LinkedTree already fences unresolved effects and honors durable owner clearance.
            if (structured && turn.Linked == null && snapshot.Invocations.Any(i => i.Status == InvocationStatus.Uncertain))
                Fail(RunFailure.Rejected);

            while (run.Status == RunStatus.Running && !stop.IsCancellationRequested)
            {
                if (run.ModelCalls == agent.Limits.MaxModelCalls)
                {
                    Fail(RunFailure.Limit);
                    break;
                }
                // A provisional assistant can be rejected before dispatch. It has no prior turn usage.
                response = null;
                if (run.ModelCalls > 0 && !retrying)
                    await EmitAsync(new MessageStarted(run.Id, MessageRole.Assistant));
                if (stop.IsCancellationRequested)
                    break;

                var attempt = new ModelAttempt(agent, stop);
                if (!await attempt.ConfigureAsync(identities, run.ModelCalls + 1))
                {
                    await attempt.Scope.ExitAsync(attempt.Scope.Outcome == MiddlewareOutcome.Failed
                        ? MiddlewareOutcome.Failed : MiddlewareOutcome.Rejected);
                    Fail(RunFailure.Rejected);
                    break;
                }

                response = new(remaining, agent.Limits.MaxToolCalls - run.ToolCalls, seen, guard);
                IReadOnlyList<MessageBlock>? blocks = null;
                long? estimate = null;
                bool awaitingFirstUpdate = false;
                bool retry = false;
                try
                {
                    var context = ModelHistory.Select(agent, snapshot, current, turn.History, turn.Linked?.History, turn.HostInput);
                    var budget = agent.Middleware.ContextBudget;
                    if (context != null) estimate = budget?.EstimateInputTokens(agent, context);
                    if (context == null || budget != null && estimate > budget.WindowTokens - budget.ResponseReserve)
                    {
                        await attempt.Scope.ExitAsync(MiddlewareOutcome.Failed);
                        Fail(RunFailure.ContextLimit);
                        break;
                    }
                    stop.ThrowIfCancellationRequested();
                    if (agent.RevisionAuthorized != null && !await agent.RevisionAuthorized(stop) ||
                        guard?.Allowed(agent, context) == false || turn.HostAllows?.Invoke(null) == false || session?.StillVisible() == false)
                    {
                        await attempt.Scope.ExitAsync(MiddlewareOutcome.Rejected);
                        Fail(RunFailure.Rejected);
                        break;
                    }
                    stop.ThrowIfCancellationRequested();
                    run = run with { ModelCalls = run.ModelCalls + 1 };
                    trace?.Start();
                    awaitingFirstUpdate = true;
                    await foreach (var update in attempt.Client.GetStreamingResponseAsync(context, attempt.Options, stop))
                    {
                        awaitingFirstUpdate = false;
                        stop.ThrowIfCancellationRequested();
                        await response.AppendAsync(update, run.Id, events, stop);
                    }
                    awaitingFirstUpdate = false;
                    stop.ThrowIfCancellationRequested();
                    blocks = response.Finish();
                }
                catch (SensitiveDataMiddleware.Blocked)
                {
                    await attempt.Scope.ExitAsync(MiddlewareOutcome.Rejected);
                    Fail(RunFailure.Rejected);
                    break;
                }
                catch (Exception error)
                {
                    retry = awaitingFirstUpdate && attempt.RetryOnce && !retrying &&
                        run.ModelCalls == 1 && error is not OperationCanceledException;
                }

                var outcome = await attempt.Scope.ExitAsync(blocks == null
                    ? MiddlewareOutcome.Failed : MiddlewareOutcome.Succeeded);
                trace?.End(run.ModelCalls, estimate, response.Usage, outcome);
                if (retry && !attempt.Scope.CallbackFailed && !stop.IsCancellationRequested)
                {
                    retrying = true;
                    continue;
                }
                retrying = false;
                if (blocks == null || outcome != MiddlewareOutcome.Succeeded)
                {
                    if (guard == null)
                        foreach (var id in response.ProposedIds)
                            rejected.Add(new(run.Id, id, "Tool request rejected."));
                    Fail(response.Failure);
                    break;
                }

                if (guard != null)
                {
                    for (int i = 0; i < blocks.Count; i++)
                        if (blocks[i] is TextBlock text)
                            await events.WriteAsync(new TextDelta(run.Id, text.Text) { ContentIndex = i, Usage = response.Usage }, stop);
                    stop.ThrowIfCancellationRequested();
                }
                remaining -= response.Characters;
                if (response.ProposedIds.Count == 0)
                    final = Message(MessageRole.Assistant, blocks);
                else
                    await DispatchBatchAsync(blocks);

                if (run.Status != RunStatus.Running || stop.IsCancellationRequested)
                    break;
                if (requested != null || turn.Linked?.Control != null)
                {
                    run = run with { Status = RunStatus.Completed };
                    break;
                }
                InputClaim? batch = null;
                if (turn.HostInput == null && run.ModelCalls < agent.Limits.MaxModelCalls && _store is IQueuedAgentStore queue)
                {
                    var decision = await SteerAsync(queue);
                    if (!decision.Checked && final == null)
                    {
                        // Explicit reconciliation requires a settled owner.
                        // Leave all unclaimed inputs pending and the paired tools intact.
                        run = run with { Status = RunStatus.Interrupted };
                        break;
                    }
                    batch = decision.Claim;
                }
                if (batch is { } steering)
                {
                    lease = steering.Lease;
                    if (final != null)
                    {
                        current.Add(final);
                        output.Add(final);
                        await EmitAsync(new MessageEnded(final) { Usage = response.Usage });
                        final = null;
                    }
                    current.AddRange(steering.Inputs);
                    await EmitAsync(Changed(steering));
                    foreach (var message in steering.Inputs)
                        await EmitAsync(new MessageEnded(message));
                    identities = Identities(steering);
                    await AuthorizeAsync();
                }
                else if (final != null)
                    run = run with { Status = RunStatus.Completed };
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // A cancelled steering transaction left its inputs pending.
        }
        catch (DispatchStoppedException)
        {
            run = run with { Status = RunStatus.Cancelled, Failure = null };
        }
        catch (QueueLimitException)
        {
            Fail(RunFailure.Limit);
        }
        finally
        {
            var outcome = run.Status switch
            {
                RunStatus.Completed => MiddlewareOutcome.Succeeded,
                RunStatus.Interrupted => MiddlewareOutcome.Interrupted,
                _ when scope.Outcome == MiddlewareOutcome.Failed => MiddlewareOutcome.Failed,
                _ when run.Failure == RunFailure.Rejected => MiddlewareOutcome.Rejected,
                _ => MiddlewareOutcome.Failed
            };
            if (await scope.ExitAsync(outcome) == MiddlewareOutcome.Failed && run.Status == RunStatus.Completed)
                Fail(RunFailure.Rejected);
            events.Complete();
        }

        var expired = deadline.IsCancellationRequested || turn.HostExpired?.Invoke() == true;
        if (expired || stop.IsCancellationRequested)
            run = expired
                ? run with { Status = RunStatus.Failed, Failure = RunFailure.Timeout }
                : run with { Status = RunStatus.Cancelled, Failure = null };

        if (requested != null && run.Status == RunStatus.Completed)
        {
            if (await Handoffs.TryCommitHandoffAsync(run, lease.Revision, requested, CancellationToken.None) != null)
            {
                trace?.Settled(run, agent.Identity.Id, turn.Linked?.SourceTaskId ?? turn.Linked?.DetachedTaskId, turn.Wake);
                return new(run, [.. output]) { Usage = response?.Usage, Rejections = [.. rejected], Handoff = requested };
            }
            Fail(RunFailure.Rejected);
        }
        if (turn.Linked is { } linked)
            run = await linked.Tree.DecideAsync(() => linked.Tree.Finish(linked, run, lease.Revision, final), owner: linked);
        else
            await _store.CommitAsync(run, lease.Revision, run.Status == RunStatus.Completed && final != null ? [final] : [], CancellationToken.None);
        if (run.Status != RunStatus.Completed)
            final = null;
        if (final != null)
            output.Add(final);
        trace?.Settled(run, agent.Identity.Id, turn.Linked?.SourceTaskId ?? turn.Linked?.DetachedTaskId, turn.Wake);
        return new(run, [.. output]) { Usage = response?.Usage, Rejections = [.. rejected], DetachedTaskId = turn.Linked?.DetachedTaskId };

        async ValueTask<SteeringDecision> SteerAsync(IQueuedAgentStore queue)
        {
            async ValueTask<InputClaim?> Claim()
            {
                // Check after entering the tree's queue gate. A reply already in flight
                // can settle, but retirement must leave additional input pending.
                if (agent.LinkedOnly && !await agent.RevisionAuthorized!(stop)) return null;
                return await queue.SteerAsync(run, lease.Revision, final, Modes.Steering, agent.Limits, stop);
            }
            return turn.Linked is { } owner && _store is IPersistentTaskStore && owner.Tree.Root.Id == run.ThreadId
                ? await owner.Tree.SteerAsync(Claim, final != null, stop) : new(true, await Claim());
        }

        static RunContext[] Identities(InputClaim batch) =>
            [.. batch.Inputs.Select(m => new RunContext(m.ThreadId, m.RunId, ((TextBlock)m.Content[0]).Text))];

        async ValueTask AuthorizeAsync()
        {
            foreach (var identity in identities)
                foreach (var layer in agent.Middleware.Run)
                    if (!await scope.EnterAsync(next => layer(identity, after => next(after, null), stop)))
                    {
                        Fail(RunFailure.Rejected);
                        return;
                    }
        }

        void Fail(RunFailure failure) => run = run with { Status = RunStatus.Failed, Failure = failure };

        async ValueTask DispatchBatchAsync(IReadOnlyList<MessageBlock> blocks)
        {
            var effective = blocks.ToArray();
            List<ToolPlan> plans = [];
            bool uncertain = false, failed = false, stalled = false;
            try
            {
                if (turn.Linked is { } preparing && effective.OfType<ToolCallBlock>().Any(c => _linked!.IsControl(session == null ? c.Name : DeferredCalls.Target(c) ?? c.Name)))
                    await preparing.Tree.RefreshAsync(preparing);
                for (int i = 0; i < effective.Length; i++)
                {
                    if (effective[i] is not ToolCallBlock call)
                        continue;
                    var plan = new ToolPlan(call, new(run.ThreadId, run.Id, call.CallId), stop, session, structured);
                    plans.Add(plan);
                    if (session != null || !agent.Middleware.Tool.IsEmpty)
                        await plan.PrepareAsync(agent);
                    failed |= plan.Scope.Outcome == MiddlewareOutcome.Failed;
                    effective[i] = plan.Call;
                }
                run = run with { ToolCalls = run.ToolCalls + plans.Count };
                await CheckpointAsync(Message(MessageRole.Assistant, effective));
                if (session != null)
                {
                    var projected = new Queue<ToolCallBlock>(plans.Select(p => p.Projected));
                    var saved = current[^1];
                    current[^1] = new(saved.ThreadId, saved.RunId, saved.Ordinal, saved.CreatedUtc, saved.Role,
                        effective.Select(b => b is ToolCallBlock ? projected.Dequeue() : b));
                }
                bool mixed = plans.Count > 1 && plans.Any(p =>
                    turn.History != null && HandoffPolicy.IsControl(p.RequestedName) ||
                    turn.Linked != null && _linked!.IsControl(p.RequestedName));
                foreach (var plan in plans)
                {
                    trace?.StartTool();
                    var call = plan.Call;
                    var outcome = plan.Scope.Outcome;
                    if (turn.Linked is { } dispatching && _linked!.IsControl(call.Name))
                        await dispatching.Tree.RefreshAsync(dispatching);
                    if (turn.HostAllows?.Invoke(call.Name) == false)
                        failed = true;
                    if (!mixed && !failed && !uncertain && !stop.IsCancellationRequested && !stalled)
                        stalled = loops?.Block(call) == true;
                    var eligible = !mixed && !failed && !uncertain && !stop.IsCancellationRequested && !stalled;
                    if (eligible && plan.BindForDispatch(agent) is { } prepared)
                    {
                        ToolResultBlock result;
                        bool dispatched;
                        try
                        {
                            (result, dispatched) = await InvokeAsync(call, plan, prepared);
                        }
                        catch (DispatchStoppedException)
                        {
                            await CheckpointAsync(Message(MessageRole.Tool,
                                [new ToolResultBlock(call.CallId, call.Name, structured ? ToolErrorMiddleware.Reject("dispatch_stopped") : "Stopped before execution.", true)]));
                            trace?.Receipt(call, false, InvocationStatus.Rejected, "dispatch_stopped");
                            await plan.Scope.ExitAsync(MiddlewareOutcome.Rejected);
                            failed = true;
                            continue;
                        }
                        uncertain = result.IsError;
                        if (!uncertain && turn.History != null && HandoffPolicy.IsControl(call.Name))
                            requested = turn.Proposal;
                        if (!uncertain && turn.Linked != null && _linked!.IsControl(call.Name))
                            turn.Linked.Control = call;
                        var ended = new ToolEnded(run.Id, call.CallId, result.Text, result.IsError);
                        await CheckpointAsync(Message(MessageRole.Tool, [result]), ended);
                        trace?.Receipt(call, dispatched, uncertain ? InvocationStatus.Uncertain : InvocationStatus.Succeeded);
                        session?.Observe(result, plan.Context);
                        loops?.Observe(result);
                        outcome = uncertain ? MiddlewareOutcome.Interrupted : MiddlewareOutcome.Succeeded;
                    }
                    else
                    {
                        var rejection = new ToolResultBlock(call.CallId, call.Name,
                            stalled ? ToolErrorMiddleware.Reject("no_progress") : plan.RejectionText(), true);
                        if (!stalled) loops?.Observe(rejection);
                        await CheckpointAsync(Message(MessageRole.Tool, [rejection]));
                        trace?.Receipt(call, false, InvocationStatus.Rejected,
                            stalled ? "no_progress" : eligible ? plan.RejectionCode : "skipped");
                        if (outcome == MiddlewareOutcome.Succeeded)
                            outcome = MiddlewareOutcome.Rejected;
                    }
                    failed |= await plan.Scope.ExitAsync(outcome) == MiddlewareOutcome.Failed;
                }
            }
            catch
            {
                // Storage failures propagate. Unwind any scopes still open.
                foreach (var plan in plans)
                    await plan.Scope.ExitAsync(MiddlewareOutcome.Failed);
                throw;
            }
            if (uncertain)
                run = run with { Status = RunStatus.Interrupted };
            else if (failed)
                Fail(RunFailure.Tool);
            else if (stalled)
                Fail(RunFailure.Limit);
        }

        async ValueTask<(ToolResultBlock, bool)> InvokeAsync(ToolCallBlock call, ToolPlan plan,
            ToolDescriptor.PreparedCall prepared)
        {
            if (turn.HostAllows?.Invoke(call.Name) == false ||
                agent.RevisionAuthorized != null && !await agent.RevisionAuthorized(CancellationToken.None))
                throw new DispatchStoppedException();
            lease = await _store.BeginToolAsync(run.ThreadId, run.Id, lease.Revision,
                call.CallId, CancellationToken.None);
            var dispatch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await EmitAsync(new ToolStarted(run.Id, call.CallId, call.Name) { Dispatched = dispatch.Task });
            // Let the stream reader drain the start event even if native code
            // blocks synchronously before returning its ValueTask.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                stop.ThrowIfCancellationRequested();
                // The executing checkpoint and event delivery both yielded.
                // A denial here retains the conservative uncertainty hold.
                if (turn.HostAllows is { } allowed &&
                    (agent.AllowTool?.Invoke(plan.Context, call) != true || !allowed(call.Name)))
                    throw new InvalidOperationException();
                if (agent.RevisionAuthorized != null && !await agent.RevisionAuthorized(stop) || !plan.StillAllowed(agent))
                    throw new UnauthorizedAccessException();
                var value = await prepared(plan.Context, stop, dispatch);
                stop.ThrowIfCancellationRequested();
                return (new(call.CallId, call.Name, value.GetRawText(), false, value), true);
            }
            catch (Exception)
            {
                var dispatched = !dispatch.TrySetResult(false);
                // Fence worker admission before checkpoint I/O or after-call
                // middleware can delay reporting an uncertain external effect.
                if (turn.Linked?.WorkerOwned == true)
                    Dispatch.Quarantine(run.Id);
                return (new(call.CallId, call.Name, structured ? ToolErrorMiddleware.Uncertain :
                    "Tool outcome uncertain. Do not retry.", true), dispatched);
            }
        }

        AgentMessage Message(MessageRole role, IEnumerable<MessageBlock> content) =>
            new(run.ThreadId, run.Id, snapshot.Messages.Length + (long)current.Count, DateTimeOffset.UtcNow, role, content);

        async ValueTask CheckpointAsync(AgentMessage message, ToolEnded? ended = null)
        {
            lease = await _store.CommitAsync(run, lease.Revision, [message], CancellationToken.None);
            current.Add(message);
            output.Add(message);
            if (ended != null)
                await EmitAsync(ended);
            await EmitAsync(new MessageEnded(message) { Usage = message.Role == MessageRole.Assistant ? response?.Usage : null });
        }

        async ValueTask EmitAsync(AgentEvent item)
        {
            try { await events.WriteAsync(item, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The reader may have gone away. Finish committing without blocking
                // and retain only the current bounded batch's lifecycle events.
                settlement.Add(item);
            }
        }
    }

    public async Task<RunResult> RunAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default)
    {
        RunResult? result = null;
        await foreach (var item in StreamAsync(agent, threadId, input, cancellationToken))
        {
            if (item is RunEnded ended)
                result = ended.Result;
        }

        return result ?? throw new InvalidOperationException("The stream ended without a run result.");
    }
}
