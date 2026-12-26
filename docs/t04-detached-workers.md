# T04 · Detached tasks and parent wake-up

Implementation under review for [#46](https://github.com/ricardodemauro/AgentFletch/issues/46)
under [#42](https://github.com/ricardodemauro/AgentFletch/issues/42).
Base `999dc3da66a75d99850e53628a83008f2c6e2e81` ([main CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/52005089109)).
Independent design review passed at [68d0a0a](https://github.com/ricardodemauro/AgentFletch/commit/68d0a0ab35c14baf12488c0cf2d512e9fc5c7cf6).
Independent implementation review and exact-head approval remain required.

A lead assigns a review, gets a task ID at commit and can end the conversation
turn. A human can keep working with the lead while the reviewer runs. The
reviewer has its own thread. It can ask only the lead. A question or outcome
can start one new lead run when the lead is available. The application owns
worker lifetime and decides what to show the human.

## Application entry point

Use the [registry example](v2-design.md) and an app-supplied scripted lead
that calls `detach_task` once. This example assumes no queued human input.

```csharp
using AgentFletch;
using AgentFletch.Workers;

var store = new InMemoryAgentStore();
var runner = AgentRunner.CreateDelegating(store, registry,
    linked: [new LinkedRoute("lead", "reviewer")],
    detached: [new DetachedRoute("lead", "reviewer", 1)]);
await using var worker = new DelegationWorker(runner, maxConcurrency: 2);
var lead = registry.Get("lead").Definition;
var root = await runner.CreateThreadAsync(lead.Id);
await worker.StartAsync();
var submitted = await runner.RunAsync(lead, root.Id, "Review the rollback plan in parallel.");
if (submitted.DetachedTaskId is not Guid id)
    throw new InvalidOperationException("No committed assignment.");
var status = await runner.GetDetachedAsync(root.Id, id);
// Continue serving the lead. At application shutdown, after stopping human ingress
// and settling app-owned streams, inspect both worker safety and outstanding work.
var stop = await worker.StopAsync();
var remaining = await store.ReadTasksAsync(root.Id);
```

For concurrent producers, start the [host loop](#host-readiness) for each
root before accepting input. Cancel its wait and join its owned streams
at shutdown. The ID never waits for child execution. The read can already see a question
or terminal status. For streaming, use RunEnded.Result.DetachedTaskId.
The trusted app reads the parent run and final messages by receipt RunId
through store.ReadAsync. Apply ordinary human access checks before display.
A paused or busy root requires the recovery rules below.

## Public surface

Signatures omit bodies. All existing constructors, positional members, queue
and conversation interfaces remain. Add Detached after Linked in DelegationMode.
Use [T03 types](t03-linked-delegation.md) unchanged. LinkedTask is the shared
snapshot row for compatibility. Branch on Link.Mode. ContinueParent is always
false and has no scheduling meaning for detached rows.

```csharp
// AgentFletch
public sealed record DetachedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record WakePolicy(bool Completion = true, bool Clarification = true);
public sealed record HostWork(Guid RootThreadId, Guid? DeliveryId);
public sealed record TaskState(long Version, WakePolicy Wake, LinkedState Tree,
    ImmutableArray<Guid> RequestedWakes, ImmutableArray<Guid> AuthorizedDeliveries,
    ImmutableArray<Guid> RetiredDeliveries);
public interface IDelegationTaskStore : IQueuedAgentStore
{
    ValueTask<TaskState> ReadTasksAsync(Guid rootThreadId, CancellationToken token = default);
}
// InMemoryAgentStore implements IDelegationTaskStore and the atomic port below.
// RunResult
public Guid? DetachedTaskId { get; init; }

// AgentRunner
public static AgentRunner CreateDelegating(IDelegationTaskStore store, AgentRegistry registry,
    IEnumerable<LinkedRoute> linked, IEnumerable<DetachedRoute> detached,
    LinkedLimits? limits = null, IEnumerable<HandoffRoute>? handoffs = null,
    int maxHandoffDepth = 1, int maxSwitchesPerEpisode = 8);
public ValueTask<AgentThread> CreateHandoffRootAsync(string agentId, CancellationToken token = default);
public ValueTask<HostWork> WaitForHostWorkAsync(Guid rootThreadId, CancellationToken token = default);
public IAsyncEnumerable<AgentEvent> DrainReadyAsync(AgentDefinition agent, Guid rootThreadId,
    CancellationToken token = default);
public ValueTask<LinkedTask> GetDetachedAsync(Guid rootThreadId, Guid taskId,
    CancellationToken token = default);
public ValueTask<bool> CancelDetachedAsync(Guid rootThreadId, Guid taskId,
    CancellationToken token = default);
public ValueTask SetWakeAsync(Guid rootThreadId, WakePolicy policy, CancellationToken token = default);
public ValueTask<bool> RequestWakeAsync(Guid rootThreadId, Guid deliveryId,
    CancellationToken token = default);

public sealed record TaskObservation(Guid TaskId, Guid ChildThreadId, DelegationStatus Status,
    TaskQuestion? OpenQuestion, TaskOutcome? Outcome);
public interface ITaskObservation
{
    ValueTask<TaskObservation> ReadAsync(CancellationToken token = default);
}
// AgentRunner
public ValueTask<ITaskObservation> ObserveAsync(Guid rootThreadId, Guid taskId,
    Guid childThreadId, CancellationToken token = default);

// AgentFletch.Workers (optional .NET 10 library referencing AgentFletch only)
public enum WorkerState { Stopped, Running, Stopping, Faulted, Disposed }
public sealed record WorkerStop(ImmutableArray<Guid> UnresolvedRunIds);
public sealed class WorkerFaultException : InvalidOperationException
{
    public WorkerStop Report { get; }
    internal WorkerFaultException(WorkerStop report);
}
public sealed class DelegationWorker : IAsyncDisposable
{
    public DelegationWorker(AgentRunner runner, int maxConcurrency = 4);
    public WorkerState State { get; }
    public Task<WorkerStop> Completion { get; }
    public ValueTask StartAsync(CancellationToken token = default);
    public ValueTask<WorkerStop> StopAsync(CancellationToken token = default);
    public ValueTask DisposeAsync();
}
```

GetDetachedAsync returns the current immutable row. TaskState.Tree.Eligible
uses logical eligibility independent of worker permits and lifecycle. Its order
follows T03. Return ID sets in ascending GUID order.

The app is the trusted authority. Validate tenant and exact root/task/thread
access before issuing an observation handle. Bind all three IDs once, check
the relationship on each immutable read, and expose no selector, runner,
transcript, brief, tools, sibling data or mutation through it. Issue only to
readers authorized for question and outcome text. App mediates reads for
revocable grants. Default UI shows parent output, status and final result.
No broadcast or direct child chat. Never expose raw store or runner to clients.

Unknown task/delivery throws KeyNotFoundException. Foreign root, mismatched
thread, wrong mode, unsupported operation on this runner or busy admission
throws InvalidOperationException without mutation. Validate before revealing
data. Null arguments throw ArgumentNullException. Invalid routes, grants,
collisions or limits throw ArgumentException at construction. Unsupported
atomic capability throws NotSupportedException before any write. Observe
caller cancellation before commit. After commit discover the fact by ID,
even if the caller missed the response.

## Composition and migration

- [AgentRunner](../src/AgentFletch/AgentRunner.cs) selects policy from the stored thread marker and bound runner on **every**
  entry, including queue access, resume and delivery. All modes share
  StreamCoreAsync, ExecuteAsync, middleware, checkpoints and terminal events.
- CreateThreadAsync on this factory creates a marked delegation root allowing
  both linked and detached routes. ReadLinkedAsync projects TaskState.Tree
  across modes. The app drives purely linked deliveries via DeliverAsync as in T03.
  Deliveries on or below detached edges are worker-only, including requested wakes. Reject
  manual claims of worker-owned deliveries. Preserve spent-ID empty streams.
  CancelLinkedAsync rejects detached IDs. AbortLinkedAsync remains the root
  abort entry. Ordinary, fixed Pi and foreign runners cannot attach.
- With handoff routes, CreateHandoffRootAsync instead creates a [T02](t02-handoff.md)
  root on the same runner via IHandoffStore. Require that capability up front.
  Only these roots use transfer, return and ResumeHandoffAsync. No mixed markers,
  delegation on a handoff root or switch on a delegation root in T04. This
  temporary separation keeps one reply owner. Existing constructors and
  CreateLinked keep their behavior. To migrate, settle and reconcile old work,
  keep its reader for history and create fresh roots with the desired factory.
  Never reinterpret existing snapshots. Future same-root switching needs an
  atomic check for zero live links, reservations, notices and pending input,
  plus a reviewed owner/history migration. No implicit upgrade in T05.
- Only a delegation root may detach in T04. A linked parent can otherwise
  disappear while an independent child still needs answers. Detached children
  may delegate **linked** work under configured routes and depth. Their
  linked subtree follows T03, with the worker driving these linked
  deliveries even when the root is paused. Route by the first edge below
  the root, including notices returning to the root. No detached grandchildren. Count all edges,
  including repeated agents, from root depth zero. Never silently coerce modes.

## From assignment to result

The new framework control `detach_task` takes exactly this shape. Only
`historyExchanges` is optional (default zero). No continuation flag.

```json
{"targetId":"reviewer","brief":{"objective":"Review rollback","relevantContext":"SQLite","priorDecisions":"Keep schema","constraints":"Read only","expectedResult":"List risks"},"historyExchanges":1}
```

Use [T03 control and context rules](t03-linked-delegation.md#controls-and-context)
including strict binding, single-control batches and correlated denial before
invocation. Snapshot routes per mode, reject duplicate ordinal pairs within
a mode and reserved names. Require a positive limit in every dimension,
nonnegative history ceilings and an explicit registration grant plus route
even for self. Resolve the source from the lease. Check effective rewritten
arguments, middleware and AllowTool at dispatch. Recheck invariant data,
lease, call checkpoint, owner, budgets and stop fence at settlement.

Freeze all five nonblank brief fields and the newest permitted adjacent
complete earlier user/final text exchanges at publication. Keep ordinals
and immutable content oldest first. Exclude grouped, imported, synthetic,
tool-bearing and incomplete runs. Use only target tools, model session,
skills, policy and instructions. Pin the labeled untrusted brief once on
each child attempt, the matching question on Answer and the assignment
on parent wake. Include authorized open questions with IDs. Budget mandatory
data first, then whole own runs, then approved pairs. Preflight input and
UTF-8 context at dispatch and publication and recheck at admission. Never
split tool pairs or expose private reasoning, credentials or raw errors.
The consuming app authorizes sharing and coordinates all shared resources,
including workspaces, files and browser tabs.

A successful control checkpoint says `{"requested":true}`. It ends model
rounds. Publish only after clean callbacks. Commit the ID in the task link
and project it onto the source RunResult, never promise it at ToolEnded.
Recover a lost response by (parent thread, parent run, call ID) in TaskState.
The parent can finish there or take ordinary further turns without waiting.
No implicit ContinueParent on detach or on answering a detached child.

| Before | Commit | After |
|---|---|---|
| Absent | Unique source control settles Completed | Allocate TaskLink with fresh task and child GUIDs, Detached mode, parent and root equal, ParentTaskId null, exact target/run/call. Create isolated marked thread, Ready and one Start. Release source lease. |
| Ready | Claim Start or matching Answer | Running on same child, new run ID, one receipt. |
| Running | Child commits ask_parent with text | WaitingForParent, release lease and permit, one new TaskQuestion and Question to immediate parent. |
| WaitingForParent | Question admitted | Remain waiting. Only after successful initial authorization may the parent see it on subsequent runs and answer. Human reply goes to ordinary parent input. |
| WaitingForParent | Parent commits answer_child with exact taskId, questionId and text | Archive question and answer, clear open question, Ready and one Answer to that child. Reject crossed, stale or duplicate IDs, including at settlement. |
| Running or WaitingForChild | Linked delegation, continuation or descendant reply | Apply T03 waiting, upstream relay, Answer priority, closure and final synthesis rules. Preserve ParentTaskId and root throughout. Release permit at every run end. |
| Running | Clean final with no outstanding child | Completed with bounded final text only. Oversize becomes Failed/Limit. |
| Running | Known failure or timeout | Failed with RunFailure, no success text. Uncertain effect takes precedence as Interrupted even on cancellation. |
| Any live task | Accepted task cancellation | Cancelling until safe bottom-up closure, then Cancelled or Interrupted. Idle leaves can settle in one commit. |
| Any terminal | Retry | Immutable outcome. Exactly one Result for a live parent, otherwise T03 retirement. No new execution. |

Reuse T03 strict `ask_parent` and `answer_child` inputs. Never match by
text, target or recency. Ambiguous human replies stay with the parent.
A lost answer race fails the source Rejected. No implicit external effect retry.

### Shared answer authorization

[LinkedTree](../src/AgentFletch/LinkedTree.cs) now uses one authorization
predicate for CreateLinked and CreateDelegating. This corrects T03's
receipt-only answer check. Require the live direct child in
WaitingForParent with that open question, a Question receipt matching root,
task, question, destination parent and receiving run's DeliveryId, and a
committed successful initial authorization for that exact delivery.
A different authorized sibling cannot grant access.

Before authorization, reserve declaration bytes during preflight but expose
no answer capability for the incoming question. After RecordAuthorization,
rebuild the effective declaration before the first model request. Declare
answer_child only if at least one question qualifies. Validate the selected
pair before invocation including after rewrites, at dispatch and again in
the settlement transaction. A stale selection publishes nothing. A later
model failure preserves successful initial authorization. Denial or timeout
before authorization never qualifies, even on fresh turns with known IDs.
Keep denied questions out of history and cancel explicitly for recovery.

## Task storage and transaction boundary

The [task store](../src/AgentFletch/TaskStorage.cs) owns one immutable
TaskImage per root. Both modes use the same transition logic in core.
The trusted app can read snapshots. Only the internal adapter can commit
a versioned change. The in-memory port is synchronous so no operation
suspends inside the admission gate. Its immutable collections share unchanged
pages. TaskSignals carries process-local synchronization separately from
the stored data. The approved public API is unchanged.

```csharp
internal interface IAtomicTaskStore : IDelegationTaskStore
{
    TaskImage Load(Guid rootId);
    ThreadSnapshot Snapshot(Guid id);
    bool TryCommit(TaskChange change, TaskSignals signals);
}
internal sealed record TaskChange(Guid RootId, long? ExpectedVersion, TaskImage Next,
    ThreadSnapshot? Expected = null, InputClaim? Claim = null, Run? Terminal = null,
    AgentMessage? Final = null, AgentThread? Create = null);
internal sealed record AnswerRecord(TaskQuestion Question, Guid QuestionDeliveryId,
    Guid ParentRunId, string CallId, TaskDelivery Answer);
```

Images describe logical read/write sets. No full-tree copy is required.
Providers can fetch and update only
affected rows with equivalent predicates. ExpectedVersion null means insert-only
root. Otherwise compare tree version plus all read thread revisions, owners,
active leases, actual queue contents and positions (queue writes can leave
revision unchanged). Increment tree version once per committed tree change.
Use monotonic positions and preserve creation, publication and receipt order.
At answer commit append one immutable AnswerRecord keyed by task and question
in the same change that closes the question and enqueues Answer. Preserve
original question text and ID, authorized Question delivery ID, answering
parent run and call, and the exact Answer including text, delivery ID,
position, task/question IDs and child destination. Admission or retirement
never removes the archive. Retirement creates no receipt. Keep this ledger
internal and independent of pending items and receipt retention.

Retain spent IDs, episode counts via all ledger
rows including terminal ones, authorization separately from admission, and
closing state until descendant settlement. Runtime tokens, callbacks, worker
permits and signals remain process-local. Keep a closing task's intended
outcome in TaskLedger.Closing until finalization, hidden from public outcome reads until
terminal. Never reconstruct intent from transcript text.

InMemoryAgentStore shares a short admission gate with conversation, tool and
[queue](in-memory-store.md) writes. Delegating roots bound to one runner
share its worker lifecycle gate so stop and publication are ordered. Plain
linked roots retain their per-root gates. Model and tool work runs concurrently
outside the gate. Prepare immutable deltas before install.
No await, client code, signal callback or external I/O under that gate.
A single conditional commit replaces T03's separate Add/Claim/Finish calls.
Require the atomic port at factory creation. No independent second store.
SQLite remains unsupported here. T05 must revisit the synchronous port before
adding persistence. Keep database I/O outside the runner-wide gate and
process-local signals outside the durable contract. Use short transactions
with ownership, version, lease and queue checks, unique delivery keys and
durable evidence of committed changes. Object identity only proves which
immutable image was installed in this in-memory adapter. Cross-process
ownership, restart discovery and migration require T05 review.

- Commit source terminal run, lease release, new thread, link, reservation,
  counters and pending Start together. Key by source triple and unique task ID.
  Charge LinkedLimits across both modes per root. Carry originating human
  episode through descendant work, answers and wakes. Only fresh human
  episodes gain fresh creation budgets. A lost last slot fails Limit with no
  partial publication. Count questions including archived ones.
- Commit recipient lease, revision advance, Running run with DeliveryId,
  removal of pending item and unique (destination, delivery ID) receipt
  together. Release the sender reservation once at Result claim or retirement.
  Disabled results still reserve MaxOpenTasks capacity until claimed. Use
  RequestWakeAsync or re-enable to free it. Waiting uses no execution permit.
- Record authorization before model I/O. Settle run, final message if any,
  receipt status, lease release, task transition, pause and new notices in
  one commit. Cancellation, question invalidation, retirement and policy
  changes use the same version boundary. Signal after commit.
- False comparison means no writes. Recompute from current facts without
  repeating callbacks or execution. Reject invalidated intent. On unknown
  commit outcome stop affected work, inspect receipt, source key, lease and
  checkpoints. Emit no unconfirmed event. Quarantine unresolved ownership.
  A committed Running receipt never authorizes starting another invocation.

### Missing acknowledgements

If a claim fails and the store cannot reload authoritative state, the worker
retains the proposed run ID even before RunStarted. The runner fences that
root and wakes its waiters. Inspect the store directly when it is readable.
No replacement worker may take unresolved work. A confirmed pre-claim failure
leaves the original notice pending for explicit recovery.

Cancellation stages the affected turns. Only a confirmed transition marks
them aborted and signals their tokens outside the gate. A lost acknowledgement
still surfaces the store exception. Retrying a confirmed cancellation returns
false. A failed write leaves cancellation available for another attempt.

A terminal write error faults the worker. A clean settlement requires the
exact committed task image including its receipt and outcome, a released
lease, the expected revision and terminal run, matching final output and
settled tool checkpoints. When these agree, the worker omits that run from
the unresolved report. After disposal a replacement may deliver the pending
result once if no other runs remain unresolved. A missing terminal commit or
uncertain effect keeps the run quarantined. No recovery path repeats the tool.
See the [fault and readiness tests](../tests/AgentFletch.IntegrationTests/WorkerRecoveryTests.cs).

## Host readiness

The app runs one cancellable loop per authorized delegation root. Await
WaitForHostWorkAsync, then fully consume the indicated runner stream.
A null DeliveryId selects DrainReadyAsync for idle, unpaused human backlog.
Otherwise call DeliverAsync for the eligible purely linked ID. Resolve mode
by the first edge below this root. Exclude worker-owned heads without skipping
ahead at that destination. Choose fairly among eligible destinations using
T03 order within each. A paused root cannot drain or receive, but independent
eligible linked children still progress. No wait result reserves work.

Register a root-local waiter and scan current eligibility under the same
admission gate. If ready, unregister and return immediately. Otherwise sleep
on that registration. Every eligibility-changing commit, including queue-only
writes, worker and app settlement, pause, recovery, cancellation and policy
changes, advances a root-local generation and detaches registered waiters
under the gate. Queue waiter continuations asynchronously. On signal register and
rescan before sleeping again. Coalesce changes by reading current state.
Cancel only this registration on wait cancellation. Never depend on observing
RunEnded, polling, another prompt or the worker consuming host work.

DrainReadyAsync uses the existing queued EpisodeAsync path with automatic
resume disabled. Recheck owner, lease, actual queue and pause at every claim
under the gate. If readiness vanished, end without mutation. Only explicit
DrainAsync after reconciliation may clear pause. After every settlement,
empty claim or lost admission race, loop back through registration and rescan.
If a stream is still draining, changes remain discoverable on the next scan.
Propagate genuine failures for inspection. Never retry an admitted run.

## Scheduling and recovery

1. A single worker binds exclusively to one delegating runner across roots
   through a narrow internal core dispatch port (friend access for Workers).
   Core has no Worker assembly reference. Each consumer scans and registers
   its coalescing wait in one critical section. Signal on publication, settlement,
   admission release, queue mutation, cancellation, policy change, drain and
   permit return. Each turn of the signal uses a fresh completion source. Scan until
   no eligible work or permit, then wait only if generation is unchanged.
   Always rescan on restart. No polling, timer or unbounded per-task work list.
2. Rotate roots and destinations round-robin among ready candidates. Reserve
   one global worker permit before claim for **every** worker-owned delivery,
   including root wakes and linked descendants. Hold through full stream
   enumeration and settlement or quarantine. Return on lost claim. Never
   block a permit waiting for human input, descendant or busy lease. App-owned
   runs remain subject to their own limits. Use the same internal delivery
   path into EpisodeAsync as DeliverAsync with worker ownership checked at
   claim. Consume events under normal backpressure. No second model loop.
3. Recompute T03 eligibility atomically at claim. Preserve v1 active steering
   boundaries. At idle root, pending human steering then follow-up via
   [queued input](streaming.md#steering-and-follow-up) using DrainReadyAsync precede notices, then
   oldest eligible position across both modes, then new prompt. The app drains
   any human backlog left at a control or delivery boundary and drives pure
   linked heads. The worker never drains human input. A prior prompt win
   defers the notice. A losing prompt appends nothing. Conditional enqueue
   before claim wins priority, after claim follows the active run's rules.
   No synthetic User row, QueueChanged or ContinuationOf for a delivery.
4. WakePolicy applies per root only to detached Result (all terminal states)
   and Question independently, both enabled initially. Disabled items stay
   pending at original positions, invisible to the model and skipped for
   eligibility. Start, Answer and internal linked traffic remain enabled.
   SetWakeAsync recomputes eligibility including backlog. RequestWakeAsync
   opts one pending detached root notice in regardless of policy until spent
   or invalidated. Return false for repeated request or spent ID. Reject other
   kinds. Neither operation bypasses order, pause or stop. A committed claim
   wins against later disable. A stopped worker leaves eligible heads pending
   and they retain priority. Restart to process them or disable unrequested
   wakes to permit prompts. No new detach while stopped. Existing Answer controls may commit while
   stopped and wait for restart.
5. Busy, stale or out-of-order attempts leave pending intact. Re-read after
   contention. On a definite non-contention preclaim store failure fault the
   worker and retain pending work for explicit restart after inspection.
   After admission use T03 empty InputClaim, serialized RunContext, initial
   authorization and normal model routing. A denial settles Failed/Rejected
   with no model/tool calls. Mandatory overflow settles Failed/ContextLimit.
   Never repeat consumed notices, even after timeout or lost acknowledgment.
6. Root failure, interruption, abort, disposal of an active stream or queue
   cap with backlog pauses root admission. ClearQueueAsync affects human
   input only. Inspect receipts and checkpoints, resolve uncertainty, then
   explicitly enumerate DrainAsync even when empty. Resume eligible notices
   after backlog. A failed reception retains the outcome for direct display.
   An authorized unanswered question remains pinned. For denied reception
   keep it out of later context and cancel by task ID if it cannot proceed.
   No automatic drain or retry. Unrelated children continue.

## Cancellation and worker lifetime

- Root abort pauses input and signals the active root and T03 attached
  relationships only. Exclude detached edges from attachment even during
  Question reception. Never propagate root tokens into a published detached
  subtree. Abort before detach commit discards the intent. Abort after commit
  leaves Start, running tasks, open questions, answers and results intact.
- CancelDetachedAsync checks exact root, task and mode. Return true only on
  the first live transition, false if closing or terminal. Invalidate pending
  Start, Question and Answer, clear open question and close only that task's
  linked descendants under T03 bottom-up rules. Signal tokens outside the
  transaction. A claimed parent wake continues, but cannot commit a stale
  answer. Preserve prior receipts. A terminal commit winning first stands.
  Never cancel siblings, unrelated parent work or clear input.
- Start from Stopped installs one generation and a fresh Completion task,
  initially completed with an empty report before first start. Reject a second
  binding or start while Running or Stopping. MaxConcurrency must be positive.
  Start token covers registration only. Omit detach declarations when stopped.
  Serialize the generation fence with admission and detach publication. A
  detach from a stopped generation settles Failed/Rejected without a task,
  even across restart.
- StopAsync closes that fence, enters Stopping, wakes the dispatcher and
  **drains already admitted worker runs** under their normal deadlines. No
  further claims including parent wakes. A claim that won the fence is tracked
  before stop can finish. Leave unclaimed items, questions and resulting
  notifications in the store. App-owned streams remain app-owned. Repeated
  calls join Completion. Cancelling the wait throws OperationCanceledException
  without reopening admission or declaring shutdown safe. An uncooperative
  tool keeps the lease, permit and stop pending until settled or safely
  quarantined. Use explicit task cancellation to request earlier child stop.
- Serialize binding, StartAsync, stop, disposal and quarantine on one
  lifecycle gate. Acquire exclusive runner binding at construction and keep
  it across clean stops. Before its first await DisposeAsync permanently
  fences start on this instance, closes generation admission and retains the
  binding while joining stop. A start winning first is included in that stop.
  A losing start throws ObjectDisposedException. Publish Disposed and release
  the binding together only after all owned runs settle or quarantine.
  A replacement during disposal fails immediately. Preserve unresolved IDs
  on the runner before release and reject replacement while any remain.
- At the first known quarantine or dispatcher fault close worker claims and
  detach publication immediately under the same fence, even before permit
  return. Enter Stopping and join all admitted runs. Accumulate distinct
  unresolved run IDs in ascending GUID order including Interrupted effects
  even if the Run says Cancelled. Do not clear IDs on fault or disposal.
- With neither fault nor unresolved IDs, Completion and StopAsync return an
  empty report. Unless disposing, the worker returns to Stopped and may restart.
  Quarantine alone yields Faulted and a nonempty WorkerStop. Dispatcher
  failure takes precedence, sets Faulted and faults both tasks with
  WorkerFaultException carrying the complete report even on simultaneous
  quarantine. Use a fixed message
  "Worker dispatch failed." with no inner exception or provider data.
  Faulted forbids restart. Inspect and reconcile externally. Never reclaim
  by age. Disposal propagates that same fault or throws InvalidOperationException
  for quarantine alone with the report still available through Completion.
  Repeated disposal joins the same disposal task. Stop after disposal observes
  the sealed generation's Completion. Worker stop does not settle app leases.
- The app stops ingress and joins its streams before releasing clients or
  tools. Losing the in-memory store loses pending work and deduplication.
  Exactly one logical admission per delivery within that store provides
  no exactly-once guarantee for external effects. Keep Pending → Executing
  checkpoints before invocation, pair results atomically, settle with a
  usable token and never replay uncertain work.

## Implementation acceptance matrix

Use the public example, scripted IChatClient, gated native tools and commit
barriers. Assert actual model inputs, event order, immutable snapshots,
leases, receipts and invocation counts. Force both race orders without
sleeps. Keep [LinkedTests](../tests/AgentFletch.IntegrationTests/LinkedTests.cs)
and the [v1 contracts](architecture.md) as regressions.

| Scenario | Required evidence |
|---|---|
| Submit and continue | Gate child. Obtain identical ID from RunAsync and equivalent streaming fixture at source settlement, unique thread and Start, no parent lease. Finish independent parent work, then see one idle same-root wake and final result. Recover lost submission response by source key. |
| Two simultaneous completions | Release two reviewers at a barrier with parent busy and again idle. One receipt per Result in committed position order, distinct receiving runs, peak one parent lease. Race successful and losing prompt, follow-up, steering, conditional clear and pure linked head. Verify actual input order, no dropped or fabricated rows. |
| Host readiness | Auto wake commits pure linked Start or leaves a follow-up. Force commit before registration, between scan and await, and during an app stream. Without another prompt, app alone consumes each once. Race abort after readiness and verify no implicit resume. Cancel wait and re-register, including a foreign root control. |
| Parked parent | Intermediate B asks upstream while older descendant notices accumulate. Verify only the exact later Answer can resume Ready B, then deferred eligible notices retain FIFO order in WaitingForChild. Run inside a detached subtree with one permit. |
| Backpressure | Multiple roots, permits one and two, nested linked child under detached task, same target and self-grant. Peak worker streams bounded, no permit held while waiting, other roots progress. Race last slot across modes. Retire or receive exactly once and refill. |
| Policy toggles | Independently disable completion and clarification, then both. Read retained status and question, submit ordinary prompt, request one wake twice and re-enable backlog. Race disable against claim and pause. Check order, no duplicate delivery, slot release and no hidden context leak. |
| Disabled capacity | Fill MaxOpenTasks with disabled terminal Results. Verify another delegation cannot publish. Request one wake while stopped, confirm prompt rejection without append even after disabling again. Restart, claim once, free exactly one slot and refill. |
| Retired answer | Stop worker after authorized Question, commit parent answer while stopped, cancel before claim and restart. Assert exact immutable Question and Answer correlation and text remain internally, spent ID, no Answer receipt and zero resumed calls. |
| Authorization | In linked and detached modes deny Question, reconcile and start a fresh parent turn with exact IDs. Check missing declaration, then enable a sibling question and attempt a rewritten denied pair. Zero Answer publications or child restarts. Race a valid answer with cancellation at settlement. |
| Clarification | Two identical questions from distinct tasks. Relay through parent, answer B then A. Check mandatory IDs, unchanged task/thread, fresh run and one Answer each. Reject undelivered, swapped, duplicate and stale replies, including cancellation during callbacks. |
| Abort and recovery | Run two detached tasks and attached linked work, queue human input, abort root including during Question wake. Only attached work stops. Clear leaves pause. Explicit empty and nonempty drains restore processing in order. Repeat with cap, failure and stream disposal. |
| Explicit cancellation | Cancel by ID before Start, during a gated tool, while waiting and against final settlement. Check bool, sibling isolation, bottom-up closure, invalidated notices, retained receipts, no dummy run and one terminal outcome. |
| Admission failure | Fail before commit, after commit before acknowledgment, at authorization, context preflight and model routing. Assert pending versus consumed, authorization visibility, zero denied calls, pause and manual recovery. Replay spent IDs before and after later turns. |
| Effects | Fail callbacks before publication, exceed result size, timeout, lose terminal acknowledgment and quarantine a tool. Inspect executing checkpoint, paired committed results, Interrupted precedence and zero second invocations. |
| Lifetime | No start, double start, second binding, stop versus publish/claim, idle stop, busy stop with ignored cancellation, cancelled stop wait, dispatcher fault and unresolved effects. Check Completion, leases and disposal. Restart cleanly with pending Start, Answer and Result and no missed signal. |
| Disposal fence | Race start against disposal both ways. Gate a draining run and attempt replacement before and after release. Verify one binding, no escaping generation, repeated joins and clean replacement only after disposal. |
| Combined failure | Race dispatcher failure with quarantine in both orders while another run drains. Verify immediate admission closure, sanitized fault with every unresolved ID through stop, completion and disposal, and rejected replacement after disposal. |
| Authority and history | Unknown, reverse, rewritten or ungranted route, mixed control batch, collision, depth, question and episode limits. Verify zero forbidden effects. Inspect isolated target tools/skills, frozen whole exchanges, brief exactly once, UTF-8 fit and overflow. |
| Scope | Observe one authorized task while sibling and foreign root change. Reject substituted IDs, child prompt, queue, drain and Pi attachment. No writable handle or sibling/transcript leakage. |
| Composition and store | One runner, separate handoff and delegation roots, simultaneous linked and detached tasks. Reject mixed markers, wrong runner, detached child spawning detached work, manual worker claim and unsupported provider without writes. Inject stale revision, queue-only change and stale owner. |
| Compatibility | Existing constructors and consumer, dependency, handoff, linked, queue, restart, migration and package checks pass. Preserve frozen Pi v1.11.0 stdio and WebSocket records, terminal behavior and core dependency direction. |

[Worker tests](../tests/AgentFletch.IntegrationTests/WorkerTests.cs)
exercise the optional [worker](../src/AgentFletch.Workers/DelegationWorker.cs)
through the public runner with gated fixtures. Store fault tests inject
failures on either side of a real in-memory commit. The shared linked
tests cover control, projection, cancellation and nested ordering rules.
Require independent implementation review, fixes and re-review before approval. Follow [CI](../.github/workflows/ci.yml)
and verify merged main before advancing. This draft leaves #46 open.
No hosting requirement, new dependency or version, Pi wire type, resource
manager or timed scheduling. EF Core SQLite durability belongs to #47 and
the final package-only CLI and architecture gate to #48.
