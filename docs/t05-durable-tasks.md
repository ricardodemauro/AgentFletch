# T05 · Durable delegation and recovery

Implementation under review for [#47](https://github.com/ricardodemauro/AgentFletch/issues/47)
under [#42](https://github.com/ricardodemauro/AgentFletch/issues/42).
Base `de602aed84b7905b8e64107ca6ee73fb7da6bb4c`
([main CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/52011251726)).
Independent design review passed at [f4d00fb](https://github.com/ricardodemauro/AgentFletch/commit/f4d00fbf7f142d741c9813b95fe4db1070feae21).
See the [application and operator guide](sqlite-store.md#durable-delegation).
The acceptance matrix remains the review checklist.

A reviewer finishes while the lead is busy. The process dies before the lead
sees the result. On restart the application can find the original task and
deliver its pending result. If the lead had already acquired the run, even
one instruction before the crash, the application must inspect that run.
The result remains readable but can never start a second run.

**The safe restart boundary is admission.** Publication, admission, initial
authorization, effect checkpoints and settlement are separate facts. Only
unclaimed work can be dispatched again. A receipt proves admission alone.
No store can infer that a remote effect stopped from local process death.

## How the application resumes

Keep [T03](t03-linked-delegation.md) and [T04](t04-detached-workers.md)
factories and public snapshots. Use the same SqliteAgentStore instance for
the runner and all writes of its runs. Open and migrate before serving.
The app keeps its authorized root IDs, configuration and external recovery
evidence. A trusted local operator can list root IDs in the private database
if creation acknowledgement was lost. Never auto-attach every tenant.

1. Recreate the registry, routes and limits. Call
   `AgentRunner.AttachTaskRootAsync(Guid rootId, CancellationToken token)`
   on a linked or delegating runner. Load and validate the persisted mode,
   root agent, exact ordinal route sets with history ceilings, grants needed
   by those routes, limits and every target and edge. Fail closed on mismatch.
   App must supply compatible definition versions, tools and policy, authorize
   the root and coordinate shared resources. Reapply current permissions and
   budgets on every run. Do not serialize executable configuration.
2. Attach registers that root locally once. Repeated attachment refreshes
   state without a write. Other authorized processes may attach independently.
   Attachment grants no run ownership. Reject unmarked, handoff, child and
   foreign roots. Retain single-runner binding for in-memory roots. Expose
   durable attachment through an optional internal capability, throwing
   NotSupportedException where unavailable.
3. Read ReadTasksAsync and ReadAsync for root and child IDs, including
   active runs and pending inputs. Inspect effect holds separately on both
   stores via the runner before starting workers or serving. Use the explicit recovery procedure below for abandoned
   runs. Opening and attaching never interrupt, unpause, claim or run tools.
4. For pure linked work use DeliverAsync. On delegating runners start the
   optional DelegationWorker and the app's WaitForHostWorkAsync loop for
   human backlog and pure linked heads. Stop ingress and join owned streams,
   worker and waits on shutdown. There is no framework host, distributed
   worker singleton or automatic resume of an interrupted model turn.

Keep observation scoped to the exact root/task/child triple on each read.
Unknown IDs retain KeyNotFoundException, known incompatible IDs retain
InvalidOperationException. Resolve correlations in storage even when another
root is absent from the local registry. No direct child input, Pi attachment,
new wire types or changes to ordinary and handoff roots.

## Boundary between decisions and I/O

[TaskStorage](../src/AgentFletch/TaskStorage.cs) on the in-memory path takes TaskSignals
and synchronous snapshots. [LinkedTree](../src/AgentFletch/LinkedTree.cs)
checks operation IDs for installation. Process-local signals cannot cross a
second connection. Retain IDelegationTaskStore as the public read and queue
contract. Use the shared [decision path](../src/AgentFletch/TaskDecisions.cs) for both
adapters. In-memory operations can complete synchronously under the local
gate. The [durable port](../src/AgentFletch/TaskPersistence.cs) takes immutable
values and never receives that gate or the local signals. The operations
below describe responsibilities across the runner and adapter.

| Internal operation | Contract |
|---|---|
| ReadViewAsync(root, token) | One immutable view of root, ledger, deliveries, active owners and requested conversation snapshots, with root version, change sequence, revisions and queue observations. Include foreign correlation check when needed. |
| ApplyAsync(change) | One conditional unit with fresh operation ID, expected facts, typed transition, exact proposed rows and optional claim, terminal, final or new thread. Return true on commit or false on definite conflict. Surface definite failure and unknown outcome distinctly. |
| ProveAsync(change) | Check matching durable evidence or definitive absence after writer resolution. Throw on unknown. Reload current state independently. |
| SequenceAsync and StoppedAsync | Cancellable hint to reread. A waiter never owns a delivery. Coalesce across attached roots for worker scans. |
| InspectTaskEffectHoldsAsync(root) | Both adapters return immutable per-run evidence and a consistent root sequence. Clear one hold through ApplyAsync and verify it through ProveAsync. |
| RecoverTaskRunAsync(observation, operationId, token) | Optional durable capability for conditional interruption of an abandoned run with adapter-specific exclusive ownership proof. |

Keep the immutable TaskImage as a logical projection. Extract only the pure
transition calculations from LinkedTree and [LinkedSettlement](../src/AgentFletch/LinkedSettlement.cs).
Use a fresh view per decision, including persisted active runs in place of
local membership tests. Prepare context and deltas outside transactions.
A synchronous tool validator uses prepared facts only. Refresh before dispatch
and validate the actual rewritten call again at commit. No retry of middleware,
model, tool or event emission to resolve conflicts. Keep AgentRunner's
EpisodeAsync, StreamCoreAsync and ExecuteAsync as the sole execution path.

In memory, compare and install under the existing short lock. In SQLite use
a fresh unpooled context, consistent read transaction and short non-deferred
write transaction with foreign keys enabled. SQLite may block synchronously.
Invoke the port only after leaving all runner and lifecycle locks, including
the synchronous prefix of an async call. Never hold a transaction over policy
callbacks, user code, waiting for a permit, stream output or external I/O.
Persist no gates, signals, permits, delegates, cancellation sources or cursors.

Use friend access for the approved storage assembly as for Workers. Keep
EF, migrations, file handles and SQL in Storage.Sqlite. Workers references
only core. A future provider needs its own migrations, stable ID and ordering
mapping, serialized decisions including absent rows, ownership and death
proof, authoritative commit readback and change discovery. Require the same
multi-process suite before enabling it. No generic repository, second provider,
second database transaction or new dependency.

## SQLite migration and records

Add one forward EF migration after `20261226022036_Handoffs` to
[ConversationDb](../src/AgentFletch.Storage.Sqlite/ConversationDb.cs), its
designer and snapshot. Retain all V1 tables, filtered unique Running index,
alternate run key, transcript codec, UTC mapping, input positions and
Threads.RootId (the handoff agent ID). Use side tables to avoid rewriting
old rows. Absence of membership preserves old behavior. Never import volatile
trees or reinterpret handoffs. Stop old binaries before migration and prohibit
mixed writers since old code cannot enforce new markers. Back up offline,
validate migration history as a known prefix, migrate once under exclusive
maintenance, then check expected tables, columns, checks, keys, foreign keys,
filtered indexes and foreign_key_check before traffic. Reject unknown history,
partial schema or corruption. No EnsureCreated, silent repair or destructive
downgrade. Restore an offline backup for rollback. Apply the existing
[private local directory rules](sqlite-store.md) to all files and backups.

Physical layout follows. IDs use the existing GUID mapping. Use
binary ordinal strings, explicit stable integer enum codes, checked nonnegative
64-bit positions and counters, 0/1 flags, required fields unless conditional
or marked optional. Use restrictive foreign keys and retain spent rows.

| Table | Columns, keys and indexes |
|---|---|
| TaskRoots | Root PK → Threads.Id, Factory (Linked or Delegating), Policy (versioned canonical routes and LinkedLimits), Version, ChangeSequence, NextPosition, NextCreation, NextAdmission, Paused, WakeCompletion, WakeClarification. Initially zero counters, unpaused and both wakes enabled. |
| TaskMembers | Thread PK → Threads, Root → TaskRoots, unique (Root, Thread). Include the root itself. Project LinkedRootId from this row. |
| TaskRuns | Run PK, Root, Thread, Episode, OwnerNonce, StopRequested, AtQueueCap, EffectHold, RecoveryOperation? unique. FK (Root, Thread) → members and (Thread, Run) → Runs. Index (Root, EffectHold). Retain nonce as an identity, never as authority by itself. |
| Tasks | Task PK, Root, Creation, Mode, ParentTask?, ParentThread, ParentRun, CallId, ChildThread unique, TargetId, Episode, Depth, WorkerOwned, ContinueParent, Attached, Reserved, Questions, Status, ClosingStatus?, ClosingFailure?, ClosingText?, OutcomeText?, Failure?, Objective, RelevantContext, PriorDecisions, Constraints, ExpectedResult. Unique (Root, Task), (Root, Creation), (ParentThread, ParentRun, CallId). Index (Root, Episode), (Root, Reserved, ParentThread). |
| FrozenPairs | (Task, PairPosition) PK, UserOrdinal, UserMessage, FinalMessage. Unique (Task, UserOrdinal). Store complete immutable typed text messages with original thread, run, ordinals and UTC stamps. |
| Questions | Question PK, Task, AskingRun, CallId, Text, State (Open, Answered, Invalidated). Unique (Task, Question), (AskingRun, CallId) and filtered unique Task where Open. |
| Deliveries | Delivery PK, Root, Task, Destination, Position, Kind, Question?, Text?, State (Pending, Consumed, Retired), Requested. Unique (Root, Position), (Destination, Delivery), filtered unique (Task, Kind) for Start and Result, filtered unique (Task, Question, Kind) for Question and Answer. Index (Root, State, Destination, Position). Result joins immutable terminal Tasks for outcome. |
| Receipts | Delivery PK, Destination, Run unique, Root, Admission, Authorized. FK (Destination, Delivery) → Deliveries, (Destination, Run) → Runs, Run → TaskRuns. Unique (Root, Admission). Project Run.DeliveryId by this join and receipt status/failure from Runs. |
| Answers | Question PK, Task, QuestionDelivery unique → Receipts, ParentRun, CallId, AnswerDelivery unique → Deliveries. Unique (ParentRun, CallId). Join Questions and immutable delivery fields for the full AnswerRecord, including both texts and original position even after retirement. |
| TaskCommits | Operation PK, Root, ChangeSequence, Version, Kind, Run?, Revision?, Digest. Unique (Root, ChangeSequence). Append only. Digest binds the canonical typed write set including expected facts and generated IDs to this operation. Require ObservationDigest for recovery and clearance, null otherwise. Filtered unique (Root, Run) for Kind = ClearEffectHold. Each run can incur one hold and one clearance. |

Reference TaskRoots for every Root, Tasks for every Task, and scope parent
task, task, destination and both thread endpoints by composite root keys
where present. Reference (ParentThread, ParentRun) in Runs, every source
(run, call) in ToolInvocations and every (Task, Question) in Questions
when non-null. Check enum domains, positive depth, detached root-only
without continuation, requested only while pending, nullable question/text
only populated together for Question and Answer, and outcome shape (text
only on success, failure only on Failed, closing intent only on Cancelling).
Use identical checks for closing intent. Validate cross-row invariants on
write and hydration, including topological parentage, exact endpoints,
receipt iff consumed, matching task runs, authorized question before answer,
one child per non-root member, no handoff overlap, count and sequence
consistency. Reject malformed data before dispatch. Retention grows with
history. No pruning or replay from a log in this slice.

## Transaction rules

Allocate a fresh root ID and operation ID before submission. Insert the root
thread, root, membership and CreateRoot stamp together at version and change
sequence **zero**. Bind the stamp to the original factory, policy, agent,
initial counters and IDs. On lost acknowledgement verify the stamp and
immutable membership by ID even if later writes advanced the root. Return
the original root identity on exact repeat. Reject conflicting reuse. Never
allocate a second root to resolve an unknown outcome. Keep these IDs available
to the trusted caller on error. After a crash the operator can look up the
creation stamp by root ID.

TaskCommits is evidence only. Read current state from the owning tables.
Never replay a stamp as a command. In memory keep equivalent proof for the
store lifetime, including operation IDs and original decisions.
Each subsequent marked write compares the observed sequence and
increments it once, including queue-only writes and checkpoints. Increment
TaskState.Version once per T04 tree change, independent of conversation
revision. Append the matching TaskCommits record in the same transaction.
Use checked increments and reject overflow. Keep canonical encoding versioned,
length-delimited and ordered by typed key, including nulls, exact content,
UTC values and before/after versions. Use the platform SHA-256 digest for
comparison under the trusted-writer assumption.

Re-read inside the writer transaction. Require expected root version, factory,
membership, every affected thread revision and active ID, matching Running
row and revision, nonce and live local lease for owner writes, plus original
queue observations and exact pending delivery state. Compare original values
in conditional updates and require exact affected counts. Re-evaluate the
following predicates against locked facts. Any mismatch rolls back the whole
change. Different threads can execute concurrently. A sibling commit can
invalidate a proposal without invalidating the source lease. Rebase only
pure changes on a fresh view while source intent and ownership still hold.

| Transition | Atomic writes and guards |
|---|---|
| Human admission | Validate root, agent, idle lease, pause, precedence, queue modes and limits. Use RunAdmission.Prepare, append accepted user messages, claim exact positions, insert Running run and TaskRuns, advance revision and acquire lease. Carry episode through automatic queued turns, create a fresh one only for fresh human work. |
| Delegate or detach | At clean settlement after callbacks require the exact successful control checkpoint, call ID, effective arguments, current source owner, no stop, grants, history, context and capacity. For detach also require current local worker generation. Insert marked child, Ready task, reservation, frozen pairs, Start and optional linked ContinueParent. Release source lease in this commit. Return task ID only after commit. Look up lost submissions by the source triple. |
| Delivery admission | Require first eligible item, exact recipient and dispatch mode. Atomically mark consumed, clear request, insert unauthorized receipt with next admission ordinal, start fresh leased run as above with sender episode and serialized T03 input, set receiving child Running and update attachments. Release sender reservation once for Result. No synthetic user message, continuation, queue event or claimed human input. |
| Initial authorization | After normal run authorization, check live lease, stop and exact receipt/run before setting Authorized once. Rebuild declarations before model I/O. Denial settles Failed/Rejected, mandatory overflow Failed/ContextLimit. Never expose a denied question in later context. A later model failure retains authorization. |
| Ask | Commit child settlement, WaitingForParent, question count increment, fresh Open question and one Question to immediate parent. Admission alone leaves it open. |
| Answer | Require live direct waiting child, exact task/question IDs and authorized Question receipt matching destination and receiving run's DeliveryId. Recheck after rewrites and at settlement. Mark Answered, append Answers and one Answer to the same child, set Ready and apply linked continuation rule. A lost answer race settles source Failed/Rejected. No answer by text or sibling authority. |
| Settlement | Verify settled call/result pairs. Commit final message if applicable, counters, terminal run, revision advance, receipt projection, lease release, pause, task transition and all new notices together. A control checkpoint by itself publishes nothing. A delegating or answering intermediate parent waits for children. Retain T03 synthesis rules, including rejection of a stalled final with only actionable unanswered questions and no pending work. |
| Close | Preserve intended outcome while active children or reservations remain. Invalidate open questions and retire unreachable pending items, clearing requests without receipts. Apply T03 ContinueParent survival except cancellation or unreachable destination. Finalize bottom-up only when no active run or reserved child remains. Publish one Result to a live parent, otherwise release reservation immediately. Never overwrite a terminal outcome. |

Count all ledger creations per original episode, including closed descendants.
Depth starts at zero and counts repeated agents. Reserve across both modes
until result admission or retirement, including disabled results. Charge
every question including archived and invalidated ones. Lost capacity settles
Failed/Limit without a partial assignment. Allocate creation, delivery and
admission positions in their own root-wide orders. Preserve .NET GUID order
for public sets and destination sorting. Reconstruct ByThread from child IDs.

Freeze the five effective brief fields and only approved complete adjacent
earlier human/final pairs in ordinal order, excluding imported, synthetic,
grouped, tool-bearing and incomplete runs. Use target-only configuration.
Preserve T03 mandatory untrusted labels, question and assignment pinning,
deduplication, whole runs and UTF-8 checks at dispatch, publication and
admission. Preserve bounded final text only. Oversized success becomes
Failed/Limit. Interrupted survives reduced budgets and cancellation even
when the receiving run fails ContextLimit.

### Queue, pause and ownership

Route every marked entry through marker checks, including direct store
methods. Reject generic start, terminal commit, handoff, continuation,
V1 recovery and child queue access. Share V1 checkpoint and queue helpers
inside the marked transaction. Preserve conditional and unconditional
[queue semantics](in-memory-store.md). Check QueueCondition against actual
ordered positions, text, kinds, command IDs and owner under the write lock.
A same-active-run revision advance alone is allowed by QueueCondition.
Rebase internal sequence checks accordingly. Enqueue only on an active
matching root. Clear affects pending human inputs alone. Neither advances
conversation revision. Steering claims pair any accompanying final message
and claimed inputs at the existing safe boundary. Successful controls settle
first. Never reuse claimed or cleared positions.

At idle root, drain steering then follow-up, then lowest eligible notice,
then fresh prompt. Recompute before claim. Losing prompt appends nothing.
Pause on root abort, failed, interrupted or cancelled reception, early active
stream disposal or queue cap with backlog. Only explicit DrainAsync clears
pause after reconciliation, even if empty. DrainReadyAsync cannot clear it.
Busy or paused roots do not block independent child work.

Use [T03 eligibility](t03-linked-delegation.md#eligible-work-and-receipts)
before filtering by host or worker. Ready takes only its Start or matching
archived Answer ahead of deferred descendant notices. WaitingForChild takes
eligible direct-child notices. WaitingForParent, closing, terminal and active
destinations take none. Require an idle lease in storage. Apply separate
default-on completion and clarification flags only to detached root notices.
Disabled notices keep their positions. RequestWake opts in one such pending
ID until consumed or retired. Duplicate or spent requests return false.
Neither policy nor a stopped worker lets another claimant skip an eligible
head. Spent delivery streams are empty. Reject wrong ownership or order.

Preserve Attached on direct linked publication, answer and live non-result
root reception. Release continuing attachments on unrelated root admission
and remove on close. Root abort pauses and targets the current root run and
attached linked tasks only. Explicit task cancellation checks mode and live
identity, marks Cancelling once, closes linked descendants and leaves other
runs alone. Persist StopRequested on each targeted active run in the same
transaction. Never target a successor. Signal matching local tokens only
after proof. Other owners watch that run's stop bit even while inside a tool.
A claimed parent wake can finish but cannot answer an invalidated question.
A committed stop bars later Executing transitions and control publication.
The ordering point for each tool is the **Executing commit**, which irrevocably
authorizes that owner to dispatch that call once. Check StopRequested in
the same transaction as Pending → Executing. Recheck after any conflict.

- Stop commits first. Leave the call uninvoked, pair Pending with rejection
  and settle cancellation. No ToolStarted or external effect for that call.
- Executing commits first. Stop is cooperative. Even if ToolStarted is
  backpressured or the owner has yet to enter native code, actual invocation
  can begin after the stop commits and before cancellation reaches the owner.
  Observe cancellation before invocation where possible. Keep the lease
  through settlement or safe quarantine. Treat an unproven result as
  uncertain even if the tool may never have started. Neither an event nor a
  stop acknowledgement proves the outcome. A lost Executing acknowledgement
  never authorizes dispatch by readback or a replacement owner.

### Dispatch and change discovery

The first edge determines worker ownership for the entire detached subtree,
including returns to root. Pure linked heads remain app-owned. Keep one
binding per runner, local round-robin roots and destinations and one permit
per worker stream through settlement or quarantine. Limits on active worker
streams are per runner. Open-task and episode limits are database-wide per
root. An app needing a global execution cap coordinates its processes.

For claim and detach publication, prepare outside the lifecycle gate.
Immediately before submitting the conditional write, under the gate check
the exact still-open generation and register an in-flight operation with
its proposed IDs. This is the local ordering point against stop. Release
the gate before calling the store. Stop, disposal or first fault closes
registration synchronously and joins registered writes, including detach
writes from app streams. A winner can commit while stop drains. Transfer
a winning claim to the tracked stream before removing registration. A
conflict loses registration and must pass the fence again. A stopped or
replaced generation cannot detach (Failed/Rejected). No new permits while
closing. Answer can still publish. Preserve T04 cancelled wait, disposal,
fault aggregation and replacement rules. Stopping one runner does not stop
another process.

Register local waiters before scanning. Compare observed sequence again
before sleeping. Pulse after commit, attachment, permit return and lifecycle
changes. For SQLite only, also re-read the durable sequence on a bounded
cancellable interval while waiting (500 ms for readiness and 250 ms for shared
active stop checks, plus storage latency). This explicitly relaxes T04's no-polling
implementation for cross-process discovery. A writer may die after commit
before any signal. Coalesce reads per attached root with waiters or active
stop observers, rescan on change and unconditionally at startup. Cancel
registrations on exit. No timer per delivery, lease expiry or timed task
scheduling. In-memory waits remain signal-only. Read failure wakes affected
waiters with an error and fences affected dispatch until reconciliation.

## Failure and recovery matrix

Before admitting any run, acquire its fresh exclusive V1 lease file and
register a provisional owner in the writing store. Keep the handle continuously
through commit, execution and terminal proof. Never release on an ambiguous
write. Serialize handle use and removal per run. Close after proven rollback
of admission or proven terminal commit. Never unlink a live or contested
file. A different store cannot borrow the nonce, even in the same process.
Database predicates and file ownership are both required.

| Observation | Required behavior |
|---|---|
| Lost comparison or busy writer with proven no commit | Roll back, release provisional claim resources, rescan on contention. Bound busy retries and surface persistent failures. Preserve public stale, busy and spent outcomes. Recompute a settlement only from retained results and still-owned checkpoints. |
| Definite storage failure before commit | Propagate and fault worker dispatch. Pending stays pending on failed admission. A previously admitted run stays leased if settlement failed. No cancellation signal for a rolled-back stop. |
| Commit threw, response lost or cancellation raced commit | Fence affected dispatch immediately, retain proposed run ID even before RunStarted. End original transaction and resolve writer completion before reading on a fresh connection with a writer barrier. Never infer rollback from an exception, cached entity or missing event. |
| Matching operation | Verify operation, digest, sequence, version and immutable facts. Follow later committed transitions by ID. A confirmed stop signals matching owners even though the original error surfaces. A confirmed admission without a continuing executor is unresolved and consumed. Never start from readback. |
| Terminal acknowledgement lost | Require matching terminal stamp, exact run/revision, final content, counters, receipt, published outcomes or notices, lease release for that run and all expected paired Succeeded or Rejected checkpoints. Later runs may own the thread. Only proven clean settlement omits that ID from the fault report. No fabricated terminal event. |
| Stamp absent after definitive rollback or writer barrier | Treat the proposal as unapplied only with authoritative absence and consistent before-state or explained competing commits. Keep an already active run unresolved. No automatic retry of external work. |
| Read failed, evidence contradictory or writer still in doubt | Keep quarantine, close local admission, surface sanitized failure and all unresolved IDs through stop, completion and disposal. Block local replacement. Other processes respect durable leases, consumed IDs and effect holds. Reconcile before reattachment. |

An unavailable proof fences fresh local admissions independently of active
ownership. Existing siblings can still cancel and settle against their own
lease and an authoritative view. Join them before reconciliation. Retain the
exact unresolved run and operation IDs. A retried root abort retains the
last admitted parent run and original attachments. A successor admission
or new attachment makes it stale even if the successor already settled.

Both stores reserve operation IDs across the store, including across roots
and operation kinds. Check identical retries against the original observation.
Reject conflicting reuse before mutation, without quarantine. Serialize the
uniqueness check with installation. Queue evidence covers exact positions,
claimed and remaining rows. Checkpoint evidence covers the owner, revision,
ordered calls and paired messages. Keep the original proof key on an
unresolved acknowledgement. See the [SQLite procedure](sqlite-store.md#lost-write-acknowledgements).

Write Pending with the assistant call, then Executing under owner, revision
and stop checks **before** tool dispatch. Pair result and transcript together.
For a worker-owned uncertain effect, immediately close that local worker
generation as in T04. For every uncertain effect, persist EffectHold with
the uncertain checkpoint and retain it at settlement.

### Shared hold inspection and clearance

On **both** stores a hold belongs to a run and blocks fresh admissions across
its root. The first hold takes effect at commit. A crash before the checkpoint
leaves an active lease and Executing evidence. The app must isolate shared
resources even during this window. Independent runs admitted earlier can
continue, checkpoint, settle or incur their own holds. Allow cancellation,
recovery, inspection and queue maintenance. Keep pending positions,
reservations, wake requests and pause unchanged by hold or clearance alone.

While any hold exists on the root, project empty Eligible in TaskState.Tree and
ReadLinkedAsync, including child destinations. Exclude that root from worker
scans and host readiness, including human backlog. Park on the normal change
wait instead of repeatedly returning blocked work. Other roots remain
eligible. Recheck absence of holds in every admission transaction. Explicit
prompt, pending delivery and DrainAsync fail busy without unpausing.
A raced ready-only or worker attempt returns empty. Spent IDs stay spent.
Signal on hold and clearance commits. Recompute normal eligibility only
after the last hold clears. A paused root still needs explicit drain.

Trusted AgentRunner operations for linked and delegating runners
use the same store port. They remain available while worker admission is
closed. Never expose them on observation handles or transports.

1. `InspectTaskEffectHoldsAsync(rootId, token)` returns all held runs in GUID
   order with root, thread, run, owner nonce, root version and change sequence,
   run revision, status, receipt ID if present and ordered invocation evidence
   (call IDs, statuses and paired results). Inspect active holds too. Only
   terminal runs with released ownership and complete pairs can be cleared.
2. The app verifies external settlement or safe quarantine and records its
   evidence. Calling `ClearTaskEffectHoldAsync(observation, operationId, token)`
   explicitly attests to this decision. Retain the observation and fresh
   operation ID for retries. Check authority and root first. Under serialization
   check for the operation stamp **before** comparing current versions.
   A matching ClearEffectHold stamp for the same root, run and canonical
   observation digest returns the original true, even after later writes,
   without another write or pulse. Reject any other use of that operation ID.
3. For a new operation require exact run membership. If that run's hold is
   already cleared as proven by its clearance stamp, return false without writes. Reject a never-held run,
   a stale observation of a still-held run or an active owner. Compare all
   observed facts, including change sequence, and clear just that run's bit.
   Advance version and sequence once and append the clearance stamp in that
   commit. Preserve Interrupted, Uncertain, receipt, pause and every other
   hold. Return true. Reinspect before clearing another run. On lost
   acknowledgement apply the failure matrix and retry only the identical
   request after writer resolution. Unknown proof keeps local quarantine.
   A stamp for one run can never discharge another.

### Returning the runner to service

Store clearance and local ownership are separate. Keep the original
in-memory runner and binding to its roots. A pure linked runner can resume
on that same instance after verified clearance and local settlement. If a
proof read failed, use the reconciliation operation below on the same runner
to refresh fenced roots even when there was no worker.
For a faulted worker, retain the original Completion, disposal failure and
unresolved report. Join its streams and dispose it before replacement.
Disposal alone never clears quarantine.

Provide `AgentRunner.ReconcileTaskDispatchAsync(token)` on both stores.
Under the lifecycle gate require no bound worker, generation, registered
writes, active local streams or outstanding local effect execution. Fence
new local admissions and binding during reconciliation. Outside the gate
refresh fenced roots and read authoritative evidence for each locally
unresolved ID across all attached roots. Require proven rollback with no execution or exact terminal
settlement and lease release, including a matching clearance stamp for each
held effect. A cleared uncertain run retains its historical uncertainty.
An unknown commit, missing evidence or still-owned run stays unresolved.
Recheck the local generation and quiescence under the gate, retire only
proven IDs, restore access to reconciled snapshots and signal waiters.
Always release the temporary fence. Never reset the old worker. Only an
empty unresolved set permits binding a replacement to that runner. Repeat
safely after further evidence becomes available. SQLite may instead attach
a fresh runner after operator recovery. Every fresh claim still checks the
current store holds, including holds created by another process.

This deliberately changes T03 immediate delivery after an uncertain effect
and adds an explicit exit from T04 worker quarantine. Keep all prior
pre-clearance rejection and reporting assertions. In
`InterruptedEffectSurvivesReducedParentBudget` and
`ClosureRetiresSiblingResultAndWaitsForGrandchild`, assert pending but
ineligible work first, reconcile the affected run, then exercise the original
same-runner delivery, context, closure and invocation-count assertions.
Ordinary pause, clean failures and independent in-flight work retain their
existing behavior.

### Explicit SQLite operator procedure for abandoned runs

1. Stop affected ingress and dispatch. Inspect each active run separately.
   Record root, thread, run, nonce, revision, tree version, sequence, receipt
   and invocation states via a trusted adapter inspection method. Confirm
   the original process exited and reconcile remote effects or establish
   safe external quarantine. Keep operator evidence in the app. If uncertain,
   leave blocked. Age, PID, cancellation and a missing file are insufficient.
2. AgentRunner on SQLite exposes `RecoverTaskRunAsync(observation, operationId, token)`. It takes the inspected values plus a fresh
   operation ID. Calling it explicitly attests to the checks above. It requires
   a matching root and exclusive acquisition of that run's file. Refuse
   a live handle. Re-read and compare all observed ownership and version
   facts inside the write transaction. A stale attempt changes nothing.
   Store the recovery operation ID on TaskRuns.
   A repeated exact recovery checks that ID and the original observation
   against its stamp before any new mutation and returns the recorded interruption without
   changing a later run. Never acquire a whole-tree execution lease.
3. Pair remaining Pending calls as rejected and Executing as uncertain,
   retain committed pairs, mark run Interrupted, settle its receipt without
   changing authorization, release its database lease and advance revision
   together. Never publish an unfinished control. Pause an interrupted root.
   Close an interrupted child bottom-up with Interrupted precedence, leaving
   active descendants leased and signalling their targeted stops. Retain
   pending human positions. Preserve a concurrently running parent, sibling
   or independent detached child. A result waits for its destination.
4. Persist EffectHold on recovered uncertain effects in the interruption
   transaction too. Follow the shared clearance and runner procedure above.
   Explicitly drain paused roots. A denied open question stays hidden and can
   be cancelled. An authorized one can be answered in a fresh parent turn.

## Acceptance gate for implementation

Use existing pins and deterministic local clients. Extend the
[linked](../tests/AgentFletch.IntegrationTests/LinkedTests.cs),
[worker](../tests/AgentFletch.IntegrationTests/WorkerTests.cs),
[fault](../tests/AgentFletch.IntegrationTests/WorkerRecoveryTests.cs) and
[SQLite](../tests/AgentFletch.IntegrationTests/SqliteAgentStoreTests.cs)
fixtures. Run shared cases against both adapters through public runners.
For durable cases launch independent .NET processes against one temporary
private directory. Coordinate with pipes and committed barriers, kill the
writer without disposal, wait for exit, reopen twice in fresh processes.
Use a separate append-only fixture recording external invocations by call
ID. Assert exact database rows, public snapshots, event order and invocation
counts. Timeouts bound test hangs only.

| Case | Required evidence |
|---|---|
| Exit after publication | Stop before each Start, ContinueParent, Answer, Question and Result claim in both applicable modes. Reopen with same IDs, positions, frozen context and reservations. Race two receivers. One lease, receipt and run, spent retry empty even after later turns. |
| Clarification | Exit while waiting before and after authorization, after denial and after answer publication. Two identical sibling questions, swapped IDs, rewritten denial, stale answer and cancellation race. Only exact authorized pair resumes same child once. Retire an Answer and verify complete archive without receipt. |
| Competing owners | Hold a live process inside a gated tool. Attempt stale revision, forged nonce, same-process second store, cross-process recovery and duplicate claim. Zero second effects. Kill owner, recover once, reject old writes and repeat recovery after successor admission. |
| Independent runs | Keep parent alive while child dies and reverse. Repeat with running grandchild, closing ancestor and detached sibling. Assert exact surviving leases, targeted stops, no premature result, one release per reservation and unrelated root progress during blocked storage reads. |
| Shared holds and binding | On each store admit two gated siblings before either becomes uncertain. Pause the root with detached siblings, settle both, inspect two holds and verify empty eligibility, parked host and worker with no spin, cancellation still available and unrelated root progress. Reject active clearance. Clear one, reject stale second observation, repeat first with same and different IDs, then clear second from fresh evidence. Assert no premature wake or implicit unpause. Explicitly drain and deliver each result once. Repeat unpaused, including a waiter that wakes on last clearance. Verify same in-memory runner, failed replacement before disposal and reconciliation, surviving unknown IDs and successful replacement after proof. |
| Stop versus dispatch | In separate SQLite processes gate immediately before Executing, commit stop remotely and verify zero invocations and paired rejection. Reverse the order with a barrier after Executing before native entry. Delay stop observation and ToolStarted, commit remote stop, then allow one late invocation. Also deliver cancellation before entry. Assert lease retention, exact external count, settlement or uncertainty and zero replay after restart in both schedules. |
| Creation and clearance evidence | Drop acknowledgement at sequence zero and at clearance. Advance the root, reopen SQLite and repeat by original IDs. Assert one root, one clearance stamp, original outcomes, unchanged later holds and no extra sequence increment. Reject changed payload under reused ID. Repeat with rollback and failed proof reads on both adapters. |
| Effect boundaries | Kill at Pending, Executing before invocation, after external append, after paired result and after successful control before settlement. Inspect exact pairs and interruption, zero replay, no phantom publication. Exercise hanging tool, shutdown, hold clearance and reduced parent budget. |
| Transaction faults | Inject rollback and lost acknowledgements for creation, claim before RunStarted, authorization, cancellation, checkpoint, settlement and recovery. Fail proof read, then allow later legitimate writes before proof. Check stamps, no half rows, correct worker fault IDs, confirmed stops only and no duplicate events. |
| Queue and wake | Race queue-only changes, prompt, cap, abort, clear and empty drain. Toggle both flags and request one ID while stopped. Kill writer before pulse. Park remote host, worker and cancellation observer. Verify rescan, priority, no lost wake, no skipped head and no blocked sibling on ordinary pause. |
| Lifecycle and budgets | Race stop, disposal and generation replacement on both sides of registration. Check permit return, mixed fault and quarantine reports, capacity lost at settlement, counts after reopen, upstream Answer priority, context limits, scope and foreign runner rejection. |
| Migration and parity | Upgrade empty, initial and handoff databases with active V1 leases, queued and historical rows. Reopen repeatedly. Verify unchanged V1 snapshots and recovery, constraints via invalid inserts, drift rejection and no pending model changes. Compare shared projections including ordered sets, attachments, archives and receipt authorization. |

Require independent
exact-head implementation review and [full CI](../.github/workflows/ci.yml)
including audited graph, dependency boundaries, migration drift, isolated
packages and pinned Pi parity. Keep #47 open through verified merge and
main CI. No live provider, package change, release or deployment.
