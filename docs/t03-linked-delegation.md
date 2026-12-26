# T03 · Linked child threads and clarification

Implementation under review for [#45](https://github.com/ricardodemauro/AgentFletch/issues/45)
under [#42](https://github.com/ricardodemauro/AgentFletch/issues/42), December 26 refinement.
Base `3b10fa4be2db032ac3e56063f0b918d33d97e086`. Approved design
`ecc1e328b51d9e336ddb4d172073f73ef60fb917`. Independent implementation
review and exact-head approval remain required before merge.
T02's owner merge and passing CI did not complete its automated runtime review.

A parent delegates one bounded assignment. The child owns a new thread, runs,
transcript, invocations and checkpoints. Only the parent talks to the human.
The application drives ready work in process. Every admitted run uses
[AgentRunner](../src/AgentFletch/AgentRunner.cs) and the same EpisodeAsync →
StreamCoreAsync → ExecuteAsync path, including middleware, limits and settlement.

## Public additions in AgentFletch

Signatures omit bodies. Keep all existing constructors, positional members,
store interfaces and events. Use a named factory to avoid overload ambiguity.

```csharp
public sealed record LinkedRoute(string SourceId, string TargetId, int MaxHistoryExchanges = 0);
public sealed record LinkedLimits(int MaxDepth = 1, int MaxOpenTasks = 4,
    int MaxTasksPerEpisode = 8, int MaxQuestionsPerTask = 4);
public sealed record TaskBrief(string Objective, string RelevantContext, string PriorDecisions,
    string Constraints, string ExpectedResult);
public enum DelegationMode { Linked }
public sealed record TaskLink(Guid TaskId, DelegationMode Mode, Guid RootThreadId,
    Guid? ParentTaskId, Guid ParentThreadId, Guid ParentRunId,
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
public sealed record DeliveryReceipt(TaskDelivery Delivery, Guid RunId,
    RunStatus Status, RunFailure? Failure);
public sealed record LinkedState(bool Paused, ImmutableArray<LinkedTask> Tasks,
    ImmutableArray<TaskDelivery> Pending, ImmutableArray<TaskDelivery> Eligible,
    ImmutableArray<DeliveryReceipt> Receipts);

public interface ILinkedReader
{
    ValueTask<LinkedState> ReadLinkedAsync(Guid rootThreadId, CancellationToken token = default);
}

// AgentRunner implements ILinkedReader
public static AgentRunner CreateLinked(IQueuedAgentStore store, AgentRegistry registry,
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

CreateLinked requires an optional atomic linked-store capability. Check it
before creating any thread and throw NotSupportedException if absent. Keep
the capability internal through T03. Only InMemoryAgentStore implements it.
It coordinates publication, admission and closure with existing thread writes
under one lock. Never attach a separate task dictionary to an arbitrary store.
Bind one linked runner to the store's marked roots and cancellation handles.
CreateThreadAsync marks a registered root with its own ID. Mark children with
that same root. Only the bound runner can admit work there. Check mode and
exact registered definition on every entry, including queue operations.
Reject child prompts, steering, drain and Pi attachment. Ordinary, fixed Pi
and [T02](t02-handoff.md) runners reject marked threads and vice versa.
T03 keeps handoff and linked roots separate. Existing v1 and T02 paths stay
unchanged. Later compose optional capabilities on the same AgentRunner.
An owner switch must wait for active links and pending notices to clear or
require explicit reconciliation with the original owner. Never silently
retarget a child reply. Combined routing remains out of scope here.

ReadLinkedAsync on a non-linked runner throws InvalidOperationException.
Task snapshots follow creation order. Pending is ordered by destination GUID
then position. Start and ContinueParent carry only routing fields. Question
and Answer carry QuestionId and Text, Result carries Outcome only. Unused
nullable fields are null. Resolve the brief by task ID from the frozen link.

Task IDs are unique across modes. Freeze the originating thread/run/call,
root and immediate ParentTaskId (null for a root delegation). Validate that
the preceding link owns the parent thread and shares the root. Derive depth
by following this chain. Mode is Linked throughout T03. T04 adds Detached,
Workers and a dedicated task store using the same identity, lineage, delivery
and receipt rules. T05 adds durability. No host, timers, EF task rows or restart
guarantee here. Losing the store loses receipts. Never infer work from a tool message.

ReadLinkedAsync returns an immutable root-tree snapshot for the trusted app.
Default human view shows parent output, status and final outcome. For optional
observation expose a read-only app projection filtered to authorized task and
thread IDs before returning data. Never give observers the runner, raw store
or global event stream. Keep [Pi](pi-protocol.md) unchanged on both transports.

## Application entry point

Given the [T01 registry example](v2-design.md), opt in with an explicit
route. A single consumer can drive the next eligible notice as follows.

```csharp
var store = new InMemoryAgentStore();
var runner = AgentRunner.CreateLinked(store, registry, [new LinkedRoute("lead", "reviewer", 1)]);
var parent = registry.Get("lead").Definition;
var root = await runner.CreateThreadAsync(parent.Id);
var first = await runner.RunAsync(parent, root.Id, "Delegate review of this diff.");
while (true)
{
    var state = await runner.ReadLinkedAsync(root.Id);
    if (state.Paused || state.Eligible.IsEmpty)
        break;
    var next = state.Eligible[0];
    await foreach (var item in runner.DeliverAsync(root.Id, next.DeliveryId))
    {
        if (next.ToThreadId == root.Id && item is RunEnded ended)
            Console.WriteLine(ended.Result.Run.Status);
    }
}
```

This example has no queued human input. With concurrent producers, drain
queued input first, re-read on contention and reconcile paused work explicitly.
For a relayed question send the human reply through the root's ordinary
RunAsync, then drive eligible work again. Keep the runner and store together
for the lifetime of the conversation.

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
  oversized requests. Include the recipient's own brief, authorized open
  questions and applicable declarations. Recheck before publication after
  callbacks and again at admission. Fail ContextLimit before model I/O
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
   The app reads Eligible after settlement, starts DeliverAsync for each
   listed delivery ID, consumes each stream fully, and checks again
   after each completion or human turn. Drain eligible queued human
   input first, as below. It may await distinct threads concurrently.
   Stop when only human input or explicit recovery can progress. No background
   loop inside the library. A stopped consumer can rediscover unclaimed items.
3. Allocate fresh GUIDs once and monotonic positions per destination at publication.
   Under the same lock check root, relationship, recipient, oldest eligible position,
   idle lease, pause and revision. Insert receipt (destination, delivery ID,
   new run ID), remove pending item, record Running run with DeliveryId and
   acquire lease atomically. Increment recipient revision once. Use an empty
   InputClaim.Inputs. For every delivery kind create exactly one initial
   RunContext with recipient thread ID, new run ID, serialized input and
   DeliveryId. Invoke normal run authorization before any model call and
   normal model-routing middleware on each attempt using that context.
   Denial settles Failed/Rejected with zero model or tool calls. Exclude
   denied input from future history. No synthetic transcript row, User
   event, QueueChanged or ContinuationOf. Emit RunStarted, normal content/tool events, RunError on
   failure where applicable, then RunEnded after terminal commit. Ordering is
   by commit across streams. A reader need not already have seen RunEnded.
4. Consumed or invalidated delivery IDs yield an empty stream even after later
   runs. Unknown IDs throw KeyNotFoundException. Wrong root, busy, paused or
   out-of-order claims throw InvalidOperationException without mutation.
   Re-read pending work after contention. Never retry an admitted run from a
   missing acknowledgement. On uncertain writes propagate the error, inspect
   receipts and leases, emit no unconfirmed lifecycle event and never replay
   model output or tool effects.
## Eligible work and receipts

ReadLinkedAsync computes Pending, Eligible and Receipts in one consistent
read. Eligible contains at most one item per destination, the lowest position
that passes both tables below and the queue rules. Recompute inside every
admission transaction. A snapshot reserves nothing. Deferred items retain
their positions. Never require an ineligible head to drain first.

| Destination state (always idle) | Permitted deliveries |
|---|---|
| Unpaused root | ContinueParent, Question or Result from its own direct links. |
| Ready | Only its own Start on first admission or its exact Answer after the corresponding upstream reply. |
| WaitingForParent | None until answer publication changes the task to Ready. Older descendant notices retain their positions while the required Answer takes priority. |
| WaitingForChild | ContinueParent, Question or Result from direct children, including deferred notices. |
| Running, closing, Cancelling or terminal | None. Closure retires unreachable work. |

| Notice | Additional condition |
|---|---|
| Start or Answer | Match the unique initial reservation or archived task/question reply respectively. |
| ContinueParent | Unspent true continuation for a committed delegate or answer, unless cancelled. |
| Question | Sender still WaitingForParent with that exact open question. |
| Result | Sender terminal with that outcome and outstanding reservation. |

Serialize root prompt, queue mutations, pause, publication and delivery claims
under the same lock. During a run apply normal conditional queue writes and
v1 steering boundaries except that a successful control settles first.
At idle, already queued steering then follow-up take precedence via DrainAsync,
then the oldest eligible notification, then a new prompt. A deferred notice
blocks neither human work nor an eligible answer. If a prompt wins before
publication, delivery waits. Losing prompts append nothing. Queue writes
must check the actual queue and lease even when revision is unchanged.
ClearQueueAsync only clears human input. Abort, failure, interruption and
queue cap pause admission on the affected root until explicit DrainAsync after reconciliation,
even if empty. Clear alone never resumes. Unrelated children remain independent.

Receipts project the immutable admitted delivery and its unique receiving
run's current status and failure, in admission order. Receipt means admission,
even if authorization or execution fails. Record initial run authorization
separately. A timeout before authorization leaves the question out of future
model input. A later model rejection leaves the authorized question and
both IDs available for clarification. For an uncertain acknowledgement,
read by destination and delivery ID. A Running receipt belongs to its existing
runner. For a failed, cancelled or interrupted reception, inspect the receipt,
task outcome and run checkpoints, reconcile effects and resolve any uncertainty
before explicit drain. The app can present a retained result directly or start
a fresh authorized parent turn after queued work to address a still-open
question by ID. A denied payload never enters context automatically. A failed
intermediate recipient follows subtree closure below. Never requeue a consumed
notice, repeat its run or restart the child.

## Relationship state machine

| From | Committed action | To and next work |
|---|---|---|
| Absent | Delegate | Ready with unique child, Start pending. False leaves the parent logically waiting with no lease. True permits parent work via ContinueParent, ordered before later child notices. |
| Ready | Start or Answer admitted | Running on the same child thread with fresh run ID. |
| Running | Ask | WaitingForParent, no lease, one open question and one Question delivery. |
| WaitingForParent | Question admitted | Still waiting. Parent can answer from context or relay in ordinary assistant text and end its run. Only a parent control can route the human reply. |
| WaitingForParent | Answer committed | Ready, archive question and answer together, close question, enqueue one Answer. Settle the answering parent in the same commit as below. |
| Running | Delegate or answer a descendant | Intermediate parent ends its run, releases lease and becomes WaitingForChild. Use the direct child’s ContinueParent flag. For false no self-wake. For true enqueue one ContinueParent. Root follows the same wake rule without a task status. |
| WaitingForChild | Eligible direct-child notice admitted | Running on a fresh run, retaining any other deferred notices. |
| Running | Clean final child response after all descendant results received | Completed with final assistant text only. |
| Running | Failure, timeout or uncertain effect | Failed with RunFailure (Timeout on deadline), or Interrupted when effects remain uncertain. |
| Any nonterminal | Linked cancellation | Cancelling, then Cancelled after safe settlement or Interrupted if uncertain. |
| Any terminal | Duplicate delivery, stale answer or cancellation | Immutable. No additional result, lease or execution. |

Waiting belongs to the link. A false link blocks spontaneous continuation,
never an eligible notification, queued input or new human turn on the root.
Only one open question per task. Keep authorized unanswered questions with IDs
in the parent's mandatory context on later turns, including after a failed
answer run. After denied Question reception, the app must reconcile by
ID under fresh authorization or cancel that task. Never match by agent, text, order or most recent question.
Ambiguous human input stays with the parent for clarification. Nested parents
can ask their own parent under a distinct ID and answer down one edge at a time.

A final response while descendants remain outstanding ends the run in
WaitingForChild. Require fresh synthesis after the last Result. If all
remaining children already await delivered questions with no pending wake,
an intermediate parent must answer or ask upstream. Reject an otherwise
stranded final as Failed/Rejected and close the subtree.

Each task reserves one slot through terminal publication until its Result
is admitted or retired. Publish outcome and one Result together for a live
parent, including on failure. Never forward a child transcript. A failed root turn pauses the root for recovery and leaves it open.
At intermediate task closure (failure, cancellation or interruption), atomically mark the subtree
closing, retire all undeliverable notices to closing recipients, invalidate
their IDs and request cancellation of unfinished descendants. Preserve
completed outcomes and receipts. For every pending Result retired, release
its sender's slot in that transaction. Descendants settling later commit
their outcome and retire the Result immediately if the recipient is closing.
Use a single outstanding → received or retired transition per task under
the admission lock. Only the winner releases capacity. Retirement creates
no receipt. Finish closing bottom-up, retaining the closing parent's own
slot until its live parent receives the outcome or that edge too retires.

Bound success text by recipient input and context limits. Oversize becomes
Failed/Limit with no text. An uncertain effect always retains its text-free
Interrupted outcome, even when the receiving run fails with ContextLimit.
Validate minimum control envelopes at configuration. Failed,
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
| Sequencing | Race two readers of Question and Result, retry after receipt before acknowledgement, dispose at RunStarted, retry after later turns. Verify one wake each, FIFO among eligible notices per recipient, no repeated effect, no unconfirmed events on failed commit. |
| Control boundaries | Cancel before publication, fail after-call callback, race answer with cancellation, stop after source RunEnded. Verify request alone never creates work, committed Start remains discoverable, stale answers cannot revive it. |
| Permissions and limits | Denied route, denied rewrite, mixed batch, explicit self grant, depth two, last capacity slot raced, question and creation caps. Check declarations, rejection pairs, zero unauthorized child calls and exact counters. |
| Projection | Inspect real model inputs on Start and Answer. Test zero, one, excess, grouped inputs, unrelated/tool runs, changed parent history, UTF-8 exact fit and overflow. Brief once, whole approved pairs only, target policy only. |
| Nested ordering | At depth two, B relays C’s question to root. Sibling D finishes while B waits. Assert Pending retains D’s older Result, Eligible selects only the later Answer to B. Deliver it, answer C, verify B idle in WaitingForChild, then D’s Result before any true continuation. Exercise false and true, distinct IDs, early final deferral and new synthesis after C settles. |
| Closure | Cancel B with D completed awaiting receipt and C running. Verify D’s outcome retained, no orphan notices or false receipts, late C settlement retires once. Race D receipt against closure in both orders, repeat cancel and refill every freed slot. |
| Queue and reconciliation | Race enqueue, prompt and delivery. Confirm steering then follow-up precede notices. Fail root reception after claim, inspect receipt and retained result through ReadLinkedAsync, reconcile and drain explicitly. No redelivery, repeated run or child effect. |
| Empty claims | Capture one valid initial RunContext per delivery kind and verify model routing to a distinct fake client. Deny a delivery and assert Failed/Rejected receipt, no model/tool calls, synthetic transcript rows or later history leak. |
| Store boundary | Unsupported queue store fails at construction without writes. Inspect nested root, mode, parent task and origin IDs through snapshots. Keep existing handoff and linked modes separate. |
| Failure | Model failure, deadline, oversized result and uncertain tool each produce the specified outcome once. Failed parent reception never replays child work. |
| Abort and queues | Gate uncooperative tool with linked grandchild, queue steering and follow-up, abort while waiting and during work. Check retained lease, paused queue, clear/abort interleaving, explicit drain, no automatic replay. Use an unrelated detached fixture with a cancellation counter of zero. |
| Specific cancel | During unrelated parent work cancel one true task by ID. Confirm sibling and parent progress. Race final commit in both orders and retry cancellation. |
| Compatibility | Reject direct child input and wrong mode. Check scoped observer isolation. Keep ConsumerTests, CoreDependencyTests, QueueTests, HandoffTests, RestartTests, PiTests, package and terminal fixtures green with identical stdio/WebSocket wire behavior. |

[LinkedTests](../tests/AgentFletch.IntegrationTests/LinkedTests.cs) exercises the public runner with local fixtures. Require a separate
independent exact-head implementation review, fixes and re-review, owner or
authorized approval, [full CI](../.github/workflows/ci.yml) and verified merged
main before T04. This draft leaves #45 open.
