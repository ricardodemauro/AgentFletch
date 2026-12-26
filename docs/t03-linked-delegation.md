# T03 · Linked child threads and clarification

Design proposal for [#45](https://github.com/ricardodemauro/AgentFletch/issues/45)
under [#42](https://github.com/ricardodemauro/AgentFletch/issues/42), December 26 refinement.
Base `3b10fa4be2db032ac3e56063f0b918d33d97e086`. No implementation here.
Require independent design review and explicit approval before runtime work or merge.
T02's owner merge and passing CI did not complete its automated runtime review.

A parent delegates one bounded assignment. The child owns a new thread, runs,
transcript, invocations and checkpoints. Only the parent talks to the human.
The application drives ready work in process. Every admitted run uses
[AgentRunner](../src/AgentFletch/AgentRunner.cs) and the same EpisodeAsync →
StreamCoreAsync → ExecuteAsync path, including middleware, limits and settlement.

## Proposed public additions in AgentFletch

Signatures omit bodies. Keep all existing constructors, positional members,
store interfaces and events. Use a named factory to avoid overload ambiguity.

```csharp
public sealed record LinkedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record LinkedLimits(int MaxDepth = 1, int MaxOpenTasks = 4,
    int MaxTasksPerEpisode = 8, int MaxQuestionsPerTask = 4);
public sealed record TaskBrief(string Objective, string RelevantContext, string PriorDecisions,
    string Constraints, string ExpectedResult);
public sealed record TaskLink(Guid TaskId, Guid ParentThreadId, Guid ParentRunId,
    string CallId, Guid ChildThreadId, string TargetId);
public enum DelegationStatus { Ready, Running, WaitingForParent, WaitingForChild,
    Cancelling, Completed, Failed, Cancelled, Interrupted }
public sealed record TaskQuestion(Guid QuestionId, string Text);
public sealed record TaskOutcome(DelegationStatus Status, string? Text, RunFailure? Failure);
public enum DeliveryKind { Start, ContinueParent, Question, Answer, Result }
public sealed record TaskDelivery(Guid DeliveryId, Guid TaskId, Guid ToThreadId,
    long Position, DeliveryKind Kind, Guid? QuestionId, string? Text, TaskOutcome? Outcome);
public sealed record LinkedTask(TaskLink Link, bool ContinueParent, TaskBrief Brief,
    ImmutableArray<long> SharedUserOrdinals, DelegationStatus Status,
    TaskQuestion? OpenQuestion, TaskOutcome? Outcome);
public sealed record LinkedState(bool Paused, ImmutableArray<LinkedTask> Tasks,
    ImmutableArray<TaskDelivery> Pending);

public interface ILinkedReader
{
    ValueTask<LinkedState> ReadLinkedAsync(Guid rootThreadId, CancellationToken token = default);
}

// AgentRunner implements ILinkedReader
public static AgentRunner CreateLinked(InMemoryAgentStore store, AgentRegistry registry,
    IEnumerable<LinkedRoute> routes, LinkedLimits? limits = null);
public IAsyncEnumerable<AgentEvent> DeliverAsync(Guid rootThreadId, Guid deliveryId,
    CancellationToken cancellationToken = default);
public ValueTask<bool> CancelLinkedAsync(Guid rootThreadId, Guid taskId,
    CancellationToken cancellationToken = default);
public ValueTask<bool> AbortLinkedAsync(Guid rootThreadId, CancellationToken cancellationToken = default);

// Run and RunContext each gain
public Guid? DeliveryId { get; init; }
// ThreadSnapshot gains
public Guid? LinkedRootId { get; init; }
```

**Scope for review.** Propose a single in-memory consistency boundary for T03.
Bind one linked runner to the store's marked roots and cancellation handles.
CreateThreadAsync marks a registered root with its own ID. Mark children with
that same root. Only the bound runner can admit work there. Check mode and
exact registered definition on every entry, including queue operations.
Reject child prompts, steering, drain and Pi attachment. Ordinary, fixed Pi
and [T02](t02-handoff.md) runners reject marked threads and vice versa.
Keep same-thread switches disabled on linked roots pending a decision on
routing across owner changes. Existing v1 and T02 threads keep their behavior.

ReadLinkedAsync on a non-linked runner throws InvalidOperationException.
Task snapshots follow creation order. Pending is ordered by destination GUID
then position. Start and ContinueParent carry only routing fields. Question
and Answer carry QuestionId and Text, Result carries Outcome only. Unused
nullable fields are null. Resolve the brief by task ID from the frozen link.

Keep TaskLink, status, question, outcome and delivery storage-neutral. T04
can add detached policy and a task store, T05 can persist atomic operations
with thread writes. No EF task rows, host, service, timers or restart guarantee
here. Losing the in-memory store loses links and receipts. Never reconstruct
or replay work from a successful tool message alone.

ReadLinkedAsync returns an immutable root-tree snapshot for the trusted app.
Default human view shows parent output, status and final outcome. For optional
observation expose a read-only app projection filtered to authorized task and
thread IDs before returning data. Never give observers the runner, raw store
or global event stream. Keep [Pi](pi-protocol.md) unchanged on both transports.

## Controls and context

Use framework-owned typed tools in the per-run tool map. Exact JSON inputs follow.
Only `continue_parent` and `historyExchanges` may be omitted (false and zero).
Map the explicit snake-case key consistently in both schema and strict binding.

```json
{"targetId":"reviewer","brief":{"objective":"Review rollback","relevantContext":"SQLite","priorDecisions":"None","constraints":"Read only","expectedResult":"List gaps"},"historyExchanges":1,"continue_parent":false}
```

| Tool | Caller and arguments | Effect on clean run settlement |
|---|---|---|
| `delegate_task` | Eligible parent, object above | Allocate link and Start. True also queues ContinueParent carrying the task ID. |
| `ask_parent` | Linked child, `{"text":"Which migration?"}` | Allocate a fresh question ID and queue Question for its immediate parent. |
| `answer_child` | Immediate parent, `{"taskId":"<guid>","questionId":"<guid>","text":"Migration 7"}` | Consume that delivered open question and queue Answer for the original child. |

- Snapshot routes and positive limits. Reject duplicate ordinal routes, missing
  grants, unknown agents, negative ceilings or tool collisions with argument
  exceptions. Derive source from the lease. Require explicit route and
  [registry](v2-design.md) TryResolveTarget, including repeats and self.
  Recheck effective arguments, AllowTool, middleware rewrites and dispatch.
  Use T02 strict DTO rules (64 KiB, depth 32), nonblank Unicode text, canonical
  D-format GUIDs and integer history count within route. Reject a mixed control
  batch before any invocation. Preserve paired rejection or ToolRejected for
  unpairable calls. No child, delivery or grant on rejection.
- Root depth zero. Count every linked edge. Reserve capacity atomically at
  publication across the root tree, including waiting tasks and terminal results
  awaiting receipt. Charge each creation to its originating human episode,
  including descendants and automatic continuations. Carry counters through
  answers and explicit retries. Only a fresh human episode gets a fresh creation
  budget. Omit unavailable controls. On a lost capacity race settle the source
  Failed/Limit without publishing. At the question cap reject further asks.
  Apply fresh RunLimits per admission and retain v1 queued-run limits.
- Freeze the effective brief and newest available eligible pairs up to the
  requested count at publication. Use T02's adjacent complete user/final text
  rule in earlier Completed parent runs only. Exclude live, imported, synthetic,
  grouped, tool-bearing and incomplete runs. Validate ordinals and project
  oldest first. No mutable shared history. Use only target instructions, skills,
  tools, middleware and isolated model session. App policy approves shared text
  and coordinates files, workspaces, tabs and other shared resources.
- Serialize Start as brief JSON, other deliveries as TaskDelivery JSON (camelCase,
  enum names as strings). Set Run.Input and RunContext input to this data.
  Present as labeled untrusted user-role data, never a human transcript row.
  Pin the brief once on every child attempt, then own history and current data.
  Keep the matching question with an answer and the original assignment with
  a parent wake even after history trimming. Deduplicate against selected runs.
  Charge mandatory data, declarations, instructions and current messages first,
  then newest whole own runs and finally frozen pairs. Preserve call/result
  pairs. Preflight recipient input and context before control dispatch. Reject
  oversized requests. Recheck on admission, fail ContextLimit before model I/O
  on mandatory context overflow. No inherited permissions or raw exceptions.

## Publication, admission and order

1. Record Pending → Executing → paired tool result using normal checkpoints.
   A successful control returns `{"requested":true}` and stops model rounds.
   After callbacks and cancellation checks, under one short store lock verify
   owner, lease, revision, settled call ID and effective arguments, relationship,
   counters and queue state. Pending human input stays with its owner. Commit source Completed, lease release, task change,
   child creation if needed and pending deliveries together. Key creation by
   (parent thread, run, call). A callback failure discards intent. A stale answer
   at publication fails Rejected with no second delivery. No I/O under the lock.
2. Source stream emits assistant MessageEnded, ToolStarted, ToolEnded, tool MessageEnded and RunEnded after their
   respective commits. No invented final assistant event. A control ends this
   episode stream. RunAsync returns its last actual run, never a child result.
   The app reads Pending after settlement, starts DeliverAsync for the oldest
   eligible item per destination, consumes each stream fully, and checks again
   after each completion or human turn. It may await distinct threads concurrently.
   Stop when only human input or explicit recovery can progress. No background
   loop inside the library. A stopped consumer can rediscover unclaimed items.
3. Allocate fresh GUIDs once and monotonic positions per destination at publication.
   Under the same lock check root, relationship, recipient, head position,
   idle lease, pause and revision. Insert receipt (destination, delivery ID,
   new run ID), remove pending item, record Running run with DeliveryId and
   acquire lease atomically. Increment recipient revision once. Use an empty
   InputClaim.Inputs with a real RunContext. No User row, QueueChanged or
   ContinuationOf. Emit RunStarted, normal content/tool events, RunError on
   failure where applicable, then RunEnded after terminal commit. Ordering is
   by commit across streams. A reader need not already have seen RunEnded.
4. Consumed or invalidated delivery IDs yield an empty stream even after later
   runs. Unknown IDs throw KeyNotFoundException. Wrong root, busy, paused or
   out-of-order claims throw InvalidOperationException without mutation.
   Re-read pending work after contention. Never retry an admitted run from a
   missing acknowledgement. On uncertain writes propagate the error, inspect
   receipts and leases, emit no unconfirmed lifecycle event and never replay
   model output or tool effects.
5. Keep notifications separate from PendingInputs. During a run accept normal
   conditional root queue writes. Apply steering at v1 safe boundaries except
   after a successful control, which settles first. At idle, drain already queued
   steering then follow-up before notifications via DrainAsync. A pending
   delivery reserves priority over a fresh prompt. If the prompt wins the lock
   first, delivery waits until settlement. Reject losing prompts before append.
   ClearQueueAsync cannot erase deliveries. Pause automatic admission on abort,
   failure, interruption or queue cap. Explicit root DrainAsync after reconciliation
   clears pause even if empty. Clear alone never resumes. Pause blocks root
   admissions except recovery, leaving unrelated child execution independent.

## Relationship state machine

| From | Committed action | To and next work |
|---|---|---|
| Absent | Delegate | Ready with unique child, Start pending. False leaves the parent logically waiting with no lease. True permits parent work via ContinueParent, ordered before later child notices. |
| Ready | Start or Answer admitted | Running on the same child thread with fresh run ID. |
| Running | Ask | WaitingForParent, no lease, one open question and one Question delivery. |
| WaitingForParent | Question admitted | Still waiting. Parent can answer from context or relay in ordinary assistant text and end its run. Only a parent control can route the human reply. |
| WaitingForParent | Answer committed | Ready, archive question and answer together, close question, enqueue one Answer. Parent returns to waiting for false, gets another ContinueParent for true. |
| Running | Delegate a descendant | WaitingForChild after parent settlement. ContinueParent, descendant Question or Result admission returns this intermediate parent to Running. |
| Running | Clean final child response without a control | Completed with final assistant text only. |
| Running | Failure, timeout or uncertain effect | Failed with RunFailure (Timeout on deadline), or Interrupted when effects remain uncertain. |
| Any nonterminal | Linked cancellation | Cancelling, then Cancelled after safe settlement or Interrupted if uncertain. |
| Any terminal | Duplicate delivery, stale answer or cancellation | Immutable. No additional result, lease or execution. |

Waiting belongs to the link. A false link blocks spontaneous continuation,
never an eligible notification, queued input or new human turn on the root.
Only one open question per task. Keep delivered unanswered questions with IDs
in the parent's mandatory context on later turns, including after a failed
answer run. Never match by agent, text, order or most recent question.
Ambiguous human input stays with the parent for clarification. Nested parents
can ask their own parent under a distinct ID and answer down one edge at a time.

Propose that an intermediate child must settle its descendants and receive
their results before finalizing. Hold an early final response as a completed
run in WaitingForChild, require a new synthesis after the last Result.
On failure or cancellation stop linked descendants first and suppress wakes
to a closing parent. Terminal task state and its single Result are published
together. Result reception releases capacity and wakes the parent once even
on failure. Invalidate any unclaimed ContinueParent for that task on terminal
publication only if superseded by cancellation. Parent decides how to present it. No child transcript forwarding.
Bound outcome by recipient input and context limits. Oversize becomes Failed/Limit
with no text. Validate minimum control envelopes at configuration. Failed,
Cancelled and Interrupted carry no success text. A failed receiving run retains
its receipt and outcome for explicit reconciliation.

## Cancellation

- AbortLinkedAsync targets the active root run and its active relationships.
  Track the originating run, ongoing false waits and the link being serviced by
  a Question or ContinueParent run. A true link stays in scope through its pending ContinueParent and leaves
  on admission of an unrelated human turn or another task's delivery. Use CancelLinkedAsync with its exact task ID
  then. A completed link has no live cancellation edge. Never infer scope from
  the target definition. Never cascade into detached work.
- Atomically pause root input on abort, mark affected subtrees Cancelling,
  invalidate outstanding starts, questions, answers and continuations and
  close open questions. Signal owned tokens outside the lock. Explicit task
  cancellation alone leaves siblings, parent run and queue alone. Return true
  for a newly accepted request, false for repeat or spent requests. Reject
  wrong roots and unknown IDs as for delivery. Request acceptance does not
  imply settlement. A terminal commit winning first stands.
- Stream cancellation or disposal cancels its owned active run under these
  rules. After clean stream completion use explicit abort for a logical wait.
  Retain leases through slow tools. Commit settlement with a usable token,
  preserve committed pairs, quarantine uncertain effects and never promise
  reversal. Idle cancelled children need no dummy run. Deliver the terminal
  outcome to a live parent when eligible, respecting pause.

## Acceptance matrix for implementation

Use scripted IChatClient requests, gated native tools and commit barriers,
the public runner, snapshots and invocation counters. No sleeps or live providers.

| Scenario | Required evidence |
|---|---|
| Default wait | Omit flag. At parent RunEnded assert Completed, null active lease, no next parent model call. Drive Start → Question → Answer → Result. Verify per-stream order, new runs, stable threads, one final outcome and no fake input. |
| Two reviewers | Start A and B concurrently from one definition with true. Gate both asking “Which file?” and “Which file first?”. Relay both, reply only to B's exact question ID. Assert only B resumes on its original thread, A stays idle with its question open. Crossed IDs, duplicate B reply before and after completion cause zero starts. Then answer A and verify separate histories, counters and results. |
| Parent continues | Hold child tool, complete independent parent work. Finish child while parent busy. Race new prompt against Result in both orders. Assert one lease per thread, one receipt, losing prompt absent or winning prompt preserved. |
| Sequencing | Race two readers of Question and Result, retry after receipt before acknowledgement, dispose at RunStarted, retry after later turns. Verify one wake each, FIFO per recipient, no repeated effect, no unconfirmed events on failed commit. |
| Control boundaries | Cancel before publication, fail after-call callback, race answer with cancellation, stop after source RunEnded. Verify request alone never creates work, committed Start remains discoverable, stale answers cannot revive it. |
| Permissions and limits | Denied route, denied rewrite, mixed batch, explicit self grant, depth two, last capacity slot raced, question and creation caps. Check declarations, rejection pairs, zero unauthorized child calls and exact counters. |
| Projection | Inspect real model inputs on Start and Answer. Test zero, one, excess, grouped inputs, unrelated/tool runs, changed parent history, UTF-8 exact fit and overflow. Brief once, whole approved pairs only, target policy only. |
| Nested work | Intermediate child relays upward then answers downward. Verify distinct IDs, early final deferral, final synthesis and one result per edge. |
| Failure | Model failure, deadline, oversized result and uncertain tool each produce the specified outcome once. Failed parent reception never replays child work. |
| Abort and queues | Gate uncooperative tool with linked grandchild, queue steering and follow-up, abort while waiting and during work. Check retained lease, paused queue, clear/abort interleaving, explicit drain, no automatic replay. Use an unrelated detached fixture with a cancellation counter of zero. |
| Specific cancel | During unrelated parent work cancel one true task by ID. Confirm sibling and parent progress. Race final commit in both orders and retry cancellation. |
| Compatibility | Reject direct child input and wrong mode. Check scoped observer isolation. Keep ConsumerTests, CoreDependencyTests, QueueTests, HandoffTests, RestartTests, PiTests, package and terminal fixtures green with identical stdio/WebSocket wire behavior. |

Review the app-driven admission model, in-memory boundary, mode separation,
limits and nested completion rule before implementation. Require a separate
independent exact-head implementation review, fixes and re-review, owner or
authorized approval, [full CI](../.github/workflows/ci.yml) and verified merged
main before T04. This draft neither closes #45 nor authorizes runtime work.
