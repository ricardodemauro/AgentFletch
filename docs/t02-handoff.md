# T02 · Same-thread transfer and return

Implementation for [#44](https://github.com/ricardodemauro/AgentFletch/issues/44) under
[#42](https://github.com/ricardodemauro/AgentFletch/issues/42). Review baseline
`99733de349b9cf9056daac1b40bca20d93c86333`. Reviewed design in `9ea5fb16c3da7eb495ff2fc683ee6b5a65201a59`. The
[v1 architecture](architecture.md) and [T01 registry](v2-design.md) still describe
the existing interfaces. No child thread, worker, background continuation or new wire API.

## Approved behavior

A transfer or return completes the source run and publishes the new owner
durably. The same episode immediately starts a distinct recipient run on that
thread, without waiting for human input. The human speaks directly to the active
agent. Only one lease may exist. A pending continuation reserves the next start.

Transfer carries a mandatory brief and up to two recent complete text exchanges
by default, bounded by the explicit route. Return restores the exact parent with
its own history and a return brief. Default depth is one. Never revisit an active
ancestor. Unclaimed human input blocks the switch and stays with its owner until
explicit drain or clear. The mechanics below are for independent review.

## C# surface

All additions in AgentFletch. Retain the original constructors, overloads,
positional record members, events, IAgentStore and IQueuedAgentStore. Signatures
below omit bodies. The two supplied stores implement the optional capability.

```csharp
public sealed record HandoffRoute(string SourceId, string TargetId,
    int MaxHistoryExchanges = 2, int DefaultHistoryExchanges = 2);

public sealed record HandoffChange(Guid RunId, string CallId, string FromId, string ToId,
    bool IsReturn, ImmutableArray<long> SharedUserOrdinals,
    int RemainingSwitches, int RemainingQueuedRuns);

public sealed record HandoffState(string RootId, ImmutableArray<HandoffChange> Changes,
    HandoffChange? Pending);

// Run and RunContext (each gains this property)
public Guid? ContinuationOf { get; init; }

// ThreadSnapshot
public HandoffState? Handoffs { get; init; }

// RunResult
public HandoffChange? Handoff { get; init; }

public interface IHandoffStore : IQueuedAgentStore
{
    ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token);
    ValueTask<AgentThread?> TryCommitHandoffAsync(Run completed, long expectedRevision,
        HandoffChange change, CancellationToken token);
    ValueTask<InputClaim?> TryStartContinuationAsync(Guid threadId, Guid sourceRunId,
        long expectedRevision, CancellationToken token);
}

// AgentRunner
public AgentRunner(IHandoffStore store, AgentRegistry registry,
    IEnumerable<HandoffRoute> routes, int maxDepth = 1, int maxSwitchesPerEpisode = 8);
public IAsyncEnumerable<AgentEvent> ResumeHandoffAsync(Guid threadId, Guid sourceRunId,
    CancellationToken cancellationToken = default);
```

The new constructor snapshots explicit directional tool permissions. Reject nulls,
nonpositive depth or episode cap, negative counts, duplicate ordinal pairs,
self routes, missing T01 grants or registrations and collisions with either control name on participating
definitions at configuration time (argument exceptions). Each route opts its target
into the matching return tool. A grant alone enables neither tool. A host can still
deny a particular call using AllowTool or middleware. The constructor selects
CreateHandoffThreadAsync behind the existing CreateThreadAsync after registry lookup.
A new thread has its root as AgentId and an empty change list. Ordinary and migrated
threads have null Handoffs and remain v1. No implicit conversion.

```csharp
// registry is the T01 example. store implements IHandoffStore.
var runner = new AgentRunner(store, registry, [new HandoffRoute("lead", "reviewer", 2)]);
var thread = await runner.CreateThreadAsync("lead");
// Await the last actual run, including the immediate reviewer reply.
var last = await runner.RunAsync(registry.Get("lead").Definition, thread.Id, "Request review.");
// Later human input goes to the owner at that point.
var snapshot = await store.ReadAsync(thread.Id, default);
var active = registry.Get(snapshot.Thread.AgentId).Definition;
await foreach (var item in runner.StreamAsync(active, thread.Id, "Focus on rollback."))
    Render(item);
```

On this runner require a marked thread and the exact effective definition returned
by the registry for its current AgentId. Check at EpisodeAsync admission including
DrainAsync and before enqueue. Check thread mode on clear as well. For marked
threads use conditional queue writes against the observed lease and pending
inputs. Reject mismatches before mutation (InvalidOperationException).
The ordinary runner and fixed-agent Pi host reject marked threads even when IDs
match, including after return. Check PiDispatcher attachment before exposing reads.
Store access itself is trusted. Custom adapters must preserve the marker and the
complete snapshot. A host renders the owner from Thread.AgentId and committed
RunEnded.Result.Handoff, never by parsing model prose or predicting an outcome.

## Exact model tools

Expose framework-owned typed ITool descriptors only on the per-run effective tool
map used by ModelAttempt, ToolPlan and ModelHistory. Keep the registered definition
immutable. No public imperative switch. The complete transfer arguments are

```json
{
  "targetId": "reviewer",
  "brief": {
    "objective": "Assess the migration",
    "relevantContext": "The app uses SQLite",
    "priorDecisions": "Keep the current schema compatible",
    "constraints": "Read only",
    "expectedResult": "List rollback risks"
  },
  "historyExchanges": 1
}
```

- `transfer_to_agent` requires targetId and brief. historyExchanges is an optional
  non-null Int32. Omission selects min(DefaultHistoryExchanges, MaxHistoryExchanges)
  on that route. Zero shares none. Reject negative or above-ceiling requests.
  Publish eligible ordinal target IDs, effective defaults and ceilings in the
  declaration description (JSON encoded).
  Omit the tool at maxDepth or without eligible destinations. Exclude the entire
  active ancestry including self. Root depth is zero.
- `return_to_agent` requires exactly `{"brief":{...}}` with the same five fields.
  Describe the actual outcome and remaining work. No target, history selection,
  frame ID or success flag. Offer only with a live top frame and configured inbound
  route. Pop exactly one level. No general B → A grant is created.
- All six string inputs on transfer and all five on return must be nonblank,
  valid Unicode strings. The [argument snapshot](streaming.md#explicit-tool-rounds)
  rejects unpaired surrogates before a target ID can change during JSON writing.
  Use explicit text such as "None" for empty decisions.
  Apply ToolDescriptor's strict camelCase DTO rules, 64 KiB and depth 32 limits,
  reject unknown, duplicate or null fields, and forbid source, grants and paths
  as extra parameters. No caller-supplied transcript or arbitrary run IDs.
- Derive source and frame from the leased snapshot. Check route, depth, active
  path and AgentRegistry.TryResolveTarget for pushes, or the exact parent for
  pops. Validate original arguments, each rewrite and dispatch, including
  AllowTool. Policy that depends on complete arguments cannot be predicted at
  declaration time. Never probe it with invented arguments. A hidden or denied
  call receives the ordinary correlated rejection without revealing other agents.
  A response containing a control and any other call rejects the entire batch
  before any invocation. Preserve v1 ToolRejected for unpairable proposals.

## One run, one owner

1. EpisodeAsync reads the snapshot and checks owner and mode before the normal
   StartRunAsync or StartNextAsync revision check. A competing prompt loses
   without appending input. Keep the source definition, limits, timeout, run
   middleware and lease for this entire run. Human prompts, steering and follow-up
   for an active specialist use the same APIs as for the lead.
2. ExecuteAsync uses DispatchBatchAsync for a complete model response. A valid
   control is a pure typed tool returning exactly `{"requested":true}` for either
   action. It stages intent only. Keep the existing assistant/Pending checkpoint,
   BeginToolAsync, ToolStarted, invocation, paired result commit, ToolEnded and
   MessageEnded. Preserve counts, ordered blocks and actual effective arguments.
   Reject invalid calls normally and allow bounded correction. No control can run
   alongside another effect or after an uncertain result.
3. A successful request ends model iteration **before** SteerAsync. Unwind tool and
   run callbacks under the source, then sample cancellation and timeout as at v1
   settlement. A failed callback, cancellation, timeout or interruption discards
   intent. Commit the ordinary terminal outcome with a usable token. The recorded
   request never proves transfer. Hold the lease through slow or uncooperative
   tools, including stream disposal. A committed external effect stays committed.
4. Only on clean completion call TryCommitHandoffAsync with CancellationToken.None.
   Within one in-memory lock or SQLite UpdateAsync write transaction check the
   marked thread, current owner, exact lease/run and revision, counters, complete
   pairs, final successful matching control invocation and effective target,
   valid stack operation, selected exchange references and remaining budgets.
   Require Completed with no failure. Stale or duplicate writes throw InvalidOperationException,
   malformed changes throw ArgumentException, with no partial mutation. If pending
   input exists return null without writing. The runner then commits Failed/Rejected
   on the same lease, keeps ownership and pauses the queue for explicit recovery.
   No new model attempt or silent reassignment of the pending input.
5. On success insert the change, set AgentId, complete the source run, increment
   revision once and release the lease atomically. The change itself reserves
   the next admission. No transcript append. Populate RunResult.Handoff only
   after confirmed success. StreamCoreAsync skips the usual final assistant
   MessageEnded in this case because the tool result was already emitted.
6. Yield the source RunEnded. On the next MoveNextAsync, before any queue drain,
   EpisodeAsync reads the committed snapshot, resolves the new registration and
   calls TryStartContinuationAsync. Use the same StreamCoreAsync and ExecuteAsync
   with that definition and queued = false. Iterate in the same loop for both
   directions, including a switch by a queued run. Replace the previous owner
   before the v1 owner check and bypass the empty-queue exit for a reservation.

Queue writes do not advance the run revision. Check emptiness inside step 4.
Enqueue winning first blocks the switch. The failed request is spent. After
explicit DrainAsync or ClearQueueAsync any switch requires a new tool request.
An old lease cannot enqueue after publication. Pending continuation is separate
from PendingInputs and cannot be cleared by clear_queue. During the gap reject
ordinary prompt, enqueue, StartNextAsync and drain without mutation. During the
recipient run accept only its own conditional queue writes. Preserve steering
before follow-up, explicit reconciliation after abort and the existing non-atomic
clear then abort semantics.

## Continuation admission and recovery

Use the source run ID as the idempotency key. Each change has at most one
successor. Derive Handoffs.Pending from the latest change lacking a successor.
There is no second queue or independently updated delivery flag.

| Durable state | Only permitted continuation action |
|---|---|
| Source still active, even with a successful request result | No recipient. Settle normally or recover the abandoned source under existing rules. |
| Source Completed with change, no successor | Start the reserved recipient once. Normal execution does this immediately. After interruption the host explicitly consumes ResumeHandoffAsync with that source ID. |
| Successor Running | The admitting runner alone executes. If abandoned, use ordinary exclusive recovery. Never resume the model or reissue the brief as another run. |
| Successor terminal, including Cancelled or Interrupted | Admission consumed. Reconcile effects and queue as in v1. Only a new committed change can reserve another continuation. |

Within the thread lock or SQLite write transaction verify idle lease, exact
revision, owner, empty human queue and matching pending source. Require the
completed source to be the last run and validate the correlated change. Insert
a fresh Running run with ContinuationOf = sourceRunId, zero counters and the
brief input defined below. Acquire the ordinary lease including SQLite's exclusive
handle, advance revision once and return InputClaim with empty Inputs and Remaining.
Never append a User row. Reject ContinuationOf on ordinary StartRunAsync and
preserve it on all checkpoints. A consumed key returns null even on a stale
retry, with no events or execution. Unknown or mismatched keys, other conflicts
and stale unconsumed claims throw InvalidOperationException without writing.
Serialize prompts and StartNextAsync against this same reservation in both stores.

ResumeHandoffAsync requires a handoff runner and marked thread. It validates
the snapshot, including the pending route even after a pop, checks configuration,
then uses exactly that admission and episode loop. A consumed key yields an empty
stream. Never resume on open or as a side effect of a human prompt. If another
caller wins admission during a live episode, the original stream throws
InvalidOperationException after source RunEnded. It must not claim the winner's
events or report the source as the recipient result. Hosts should resume only
after reconciling a stopped consumer. Event order is local to a single stream.
An explicit resume can win after publication but before another reader has
observed RunEnded. There is no cross-consumer event barrier.

For example, after confirming that the original reader stopped, use the durable
source key. Handle a pending human queue separately via DrainAsync or ClearQueueAsync.

```csharp
var recovered = await store.ReadAsync(thread.Id, default);
if (recovered.Handoffs?.Pending is { } pending)
{
    await foreach (var item in runner.ResumeHandoffAsync(thread.Id, pending.RunId))
        Render(item);
}
```

## Input, limits and observable ordering

- Run.Input for a continuation is the effective brief alone serialized using
  ToolDescriptor.Json in the five fields' example order. Recompute from the
  committed call, never take replacement text from the host. ContinuationOf
  distinguishes this input from a prompt. Validate recipient MaxInputChars,
  MaxInputBytes and mandatory context (including the next tool map) before
  dispatch. Reject an oversized request without switching. Recheck on resume.
  On configuration mismatch leave the reservation intact for host correction.
  Use one initial RunContext with that input and source ID even though
  claim.Inputs is empty. Run authorization, model routing and tool policy use
  recipient middleware only. If authorization fails before model I/O, later
  prompts cannot resurrect the rejected brief or its imported exchanges.
  Subsequent real steering gets normal identities.
- Each recipient gets fresh RunLimits, timeout, call IDs, retry eligibility,
  output and context budgets. The episode token spans all runs. The original
  admission token ends at first acceptance. Use a separate switch budget
  (default eight) because depth alone permits endless push/pop.
  Count both directions. At zero omit both controls and reject forged calls
  before dispatch. The final recipient still gets its turn. A new human
  episode can return later. Never reset the switch count on automatic queue
  claims. Start the queue allowance at the initial owner's MaxQueuedRuns,
  decrement on queued starts only and clamp to each new owner's limit.
  Persist both remaining counts with each change after charging the switch.
  Resume from these counts clamped to current limits, never replenished.
  Always check the handoff reservation before testing queue exhaustion. A
  switch on the final allowed queued run still starts one recipient.
- For a fully read stream the order is source tool settlement, source RunEnded,
  recipient RunStarted, ordinary assistant events, recipient RunEnded. No
  QueueChanged, User MessageEnded or fake usage for continuation admission.
  Keep per-run results separate. RunAsync drains StreamAsync and returns the
  last run including recipient failure. Observe every transition via StreamAsync
  or the snapshot. An admitted recipient failure leaves that owner in place.
- Respect pull-based backpressure. Disposal at source RunEnded or loss of the
  reader after durable publication leaves a pending reservation if unclaimed.
  Cancellation before publication follows ordinary source settlement. A racing
  publication stands. If cancelled in the gap stop automatic admission and throw
  OperationCanceledException to a continuing reader, including RunAsync. Only
  explicit resume may continue. If admission wins, enter StreamCoreAsync under
  cleanup protection immediately, even if already cancelled. Disposal at
  RunStarted or before output settles that run Cancelled with a usable token.
  Once execution starts, await safe settlement, preserve uncertain effects and
  pause unclaimed input. Never undo ownership or start another automatic run.
- On uncertain storage outcome propagate the error. Never emit RunEnded for
  an unconfirmed terminal commit or RunStarted for an unconfirmed admission.
  A previously emitted source RunEnded remains valid. Re-read the key and lease
  before recovery. Never infer rollback from absent events or replay a tool,
  provider call or streamed prefix. Idempotency covers admission only.

## Durable ownership and model visibility

The runner validates trusted registry entries, grants, route ceilings, depth,
budgets and middleware. The stores verify the durable chain, effective call and
result, counters, revision, lease and queue under their own atomic write boundary.
They share core's internal HandoffHistory and HandoffInput with the SQLite
adapter through InternalsVisibleTo. Neither store calls host policy. Closed
frames are validated from durable facts without requiring obsolete registry
entries. A custom store must preserve these invariants.

Add a nullable root ID to the thread and one append-only change row per switch
(key thread ID + source run ID, matching invocation by run and call ID, ordinal
agent IDs, return flag, budgets and ordered shared user ordinals as validated
JSON). Add nullable ContinuationOf on runs with a unique non-null reference to
the source change in the same thread. Existing rows default to null. Preserve
existing positions. The v1 SQLite start used the next message ordinal as run position
and took admission time from the first input. A cancelled continuation can
write zero messages. Allocate all new run positions independently as checked
max prior thread position + 1 (first zero), use admission UTC and keep message
ordinals contiguous from message count. In memory append to Runs independently
of Messages. Handle empty runs in history and recovery. No copied transcript,
model clients, workspace, permissions or instructions in change rows. The effective brief
is already stored in the correlated assistant call. Keep EF migration, indexes,
foreign keys and snapshot in Storage.Sqlite. Read changes together with the
ordinary snapshot ordered by run position. Use equivalent immutable values under
the in-memory store lock. Null root on migration preserves existing databases.

Reconstruct from the root, assigning each run to the frame active **before**
applying its change. A push creates a fresh frame identified by its source run
ID. A pop restores its actual predecessor including its original frame identity.
For A → B → C → B → A, the two B segments share a frame. A later visit to B
starts empty. Reject inconsistent chains, missing pairs, invalid references or
AgentId disagreement as InvalidDataException. Validate open edges, definitions,
history grants and depth against the trusted current configuration before admission.
If missing or revoked, fail closed without mutation until the host reconciles
configuration. Do not fall back to root. Closed frames grant no authority.
Only committed changes count, even if a successful tool result survives a crash.
Preserve SQLite exclusive file lease and explicit RecoverInterruptedRunAsync.
Before switch commit the old owner remains. Reject pending calls, mark executing
ones uncertain, retain settled pairs and pause pending inputs per v1. After commit
the new owner has the reserved start and recovery of the completed source must fail.

Keep the full audit snapshot available to the authorized application. Build a
separate projection for ModelHistory.Select, leaving global ordinals untouched.

- Use only the recipient's registered instructions, selected skills, model,
  middleware, tools and host-bound workspace. No inherited grants, system text,
  parent model session or shared mutable conversation cache. The host must use
  stateless or frame-isolated clients and authorize brief content in tool policy.
  Text can itself disclose sensitive data. Filtering roles cannot prevent that.
- Count each eligible exchange separately. In earlier Completed runs of the source frame,
  select adjacent single user-text and final assistant-text messages with no
  intervening call or result. Exclude grouped user batches, partial responses,
  tool-bearing runs, continuation runs and the entire live control run. Multiple
  complete exchanges separated by steering in one eligible run count separately.
  Scan newest first, skip ineligible runs and freeze the selected user ordinals
  at commit. Revalidate each pair, frame and order on read. Before admission
  compare both the frozen count and any explicit request against the current
  route ceiling, even when fewer pairs were available. A larger ceiling or
  default cannot expand the frozen set. Explicit zero stays zero. Return
  imports zero exchanges. Never forward another frame's imported history.
- Project selected pairs chronologically, then the restored frame's own history
  using v1 guard filtering and whole call/result pairs. For each selected prior
  continuation include its labeled input with its run as a unit. Skip empty
  and authorization-rejected continuations with no model call. For the current continuation
  append the labeled brief exactly once before actual current messages on every
  model attempt. Render it as untrusted structured data with a fixed handoff
  or return label (respectively `Handoff brief\n` or `Return brief\n` followed
  by the JSON) in the model's user-role data channel, never as system
  instructions, a fabricated human utterance, a tool result without its call,
  or a transcript entry. No duplicate brief from Run.Input and change metadata.
- Charge instructions, effective declarations, labeled current brief and actual
  current messages first against MaxContextBytes. Fail mandatory overflow with
  ContextLimit before model I/O. Spend remaining bytes on newest complete own
  runs then frozen shared exchanges, dropping oldest whole units. Keep projection
  separate from message ordinal calculation. Preserve v1 selection on ordinary
  threads.

## Implementation acceptance matrix

[HandoffTests](../tests/AgentFletch.IntegrationTests/HandoffTests.cs) exercises the
public runner, gated native tools and recorded model requests on **both** stores
unless scoped to SQLite. [RestartTests](../tests/AgentFletch.IntegrationTests/RestartTests.cs)
kills a process at five handoff boundaries. The [isolated package consumer](../tests/PackageConsumer/Program.cs)
also drives a same-thread round trip with a local model.

| Scenario | Required observations |
|---|---|
| Immediate push and pop | One prompt triggers A → B → A, three unique run IDs, one thread, no overlapping leases. Assert source RunEnded before each recipient RunStarted, no fake human rows/events, correct brief and middleware despite empty Inputs, final RunAsync result matches stream including failed recipient. |
| Direct human contact | Keep B active after its reply. Prompt B, steer while running, queue follow-up, then return. Inspect real client inputs, restored A history and absence of private B turns. |
| Visibility and budgets | Test two exchanges in one steered run, grouped input, default two, zero, pair-specific defaults and ceilings, skip tools, imports, incomplete turns and other frames. Check ordinal stability, UTF-8 overflow, exact budget, no secret instructions and fresh repeat visit. |
| Episode cap | Alternate push/pop across queued starts and explicit resume. Assert fresh per-run limits, persisted declining budgets, final recipient reply at zero and no further dispatch. |
| Capability checks | Inspect actual ChatOptions.Tools at root, nested and capped depth. Exercise unknown, case mismatch, self, ancestor, ungranted and policy-denied routes, forged source, invalid brief, duplicate fields, mixed batch and denied rewrite. Correlated rejection, zero effect, no switch. |
| Nested and duplicate return | Depth two, pop to immediate owner only. Replay same commit, stale lease, repeated call ID and root return. No double pop. A new call by a restored nested owner is a distinct request. |
| Prompt and queue races | Gate terminal transaction on each side of enqueue, clear, competing start and stale writer. Assert FIFO positions, one winner, no lost input, explicit drain after conflict or abort and progress on another thread. |
| Cancellation and failure | Abort, timeout, early disposal, callback failure and blocked external tool. Assert lease retention, invocation counts, uncertain result, paused queue, no replay. Inject commit failure and lost acknowledgement. Check snapshot against event order. |
| Review regressions | Race the live stream at RunEnded against two concurrent resumes. Check the loser reports no recipient events. Verify last queued switch, zero and reduced grants on reopen, empty-input authorization denial, routing, and spent keys after return or recovery. |
| Reserved admission | Stop after source commit, race two resumes, automatic start and both prompt paths. Assert one lease, one recipient execution, no duplicate events and no claim by clear or drain. Retry spent key after later switches. |
| Partial stream and storage | Dispose at source RunEnded and recipient RunStarted. Cancel before and after each commit. Lose acknowledgement on either write, reconcile actual state and verify zero-message cancellation followed by a new run without position collision. |
| Restore | Recreate runner over same store. SQLite also migrate v1, reopen across processes, crash at Pending, Executing, settled request and committed switch, verify exclusive recovery and rollback. Compare owner, frame history and grants. Reject corrupted state, removed route and v1 bypass. |
| Compatibility | Preserve ConsumerTests, CoreDependencyTests, QueueTests, RestartTests and PiTests. Keep [Pi v1.11.0](pi-protocol.md) fixtures over stdio and WebSocket, one settlement, no new messages or internal IDs. Verify isolated package consumers and terminal stdin with local fixtures. |

Require audited restore, warning-free build, full tests, format, EF model check,
package and terminal checks from [CI](../.github/workflows/ci.yml), exact-head
independent review and owner approval before merge. No dependency changes.
