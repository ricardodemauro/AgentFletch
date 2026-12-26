# T02 · Same-thread transfer and return

Design for [#44](https://github.com/ricardodemauro/AgentFletch/issues/44) under
[#42](https://github.com/ricardodemauro/AgentFletch/issues/42). Review baseline
`99733de349b9cf9056daac1b40bca20d93c86333`. **Proposal only.** The
[v1 architecture](architecture.md) and [T01 registry](v2-design.md) still describe
the shipped interfaces. No child thread, worker, background continuation or new wire API.

## Choices for Ricardo before implementation

1. **Who speaks next?** Recommend finishing the source run on successful handoff.
   The host shows the committed new owner. The next real human input starts that
   owner's run, in either direction. Is a reply from the recipient required
   immediately instead? That would require a reviewed continuation input and budget.
2. **What crosses the boundary?** Recommend the five-field brief in both directions,
   plus up to two recent complete text runs on transfer only when explicitly
   authorized by the host. Default to brief alone without a sharing grant. Is this
   sufficient, including on return?
3. **How deep?** Recommend one outstanding transfer by default, configurable
   nesting with no repeated agent on the active path. Return follows that path
   without a reverse target grant. Approve this restriction even for T01 self-grants?
4. **Pending input** should block the switch and stay with its original owner.
   Approve requiring explicit drain or clear after this conflict?

## Proposed C# surface

All additions in AgentFletch. Retain the original constructors, overloads,
positional record members, events, IAgentStore and IQueuedAgentStore. Signatures
below omit bodies. The two supplied stores implement the optional capability.

```csharp
public sealed record HandoffRoute(string SourceId, string TargetId, int MaxHistoryRuns = 0);

public sealed record HandoffChange(Guid RunId, string CallId, string FromId, string ToId,
    bool IsReturn, ImmutableArray<Guid> SharedRunIds);

public sealed record HandoffState(string RootId, ImmutableArray<HandoffChange> Changes);

// ThreadSnapshot
public HandoffState? Handoffs { get; init; }

// RunResult
public HandoffChange? Handoff { get; init; }

public interface IHandoffStore : IQueuedAgentStore
{
    ValueTask<AgentThread> CreateHandoffThreadAsync(string agentId, CancellationToken token);
    ValueTask<AgentThread?> TryCommitHandoffAsync(Run completed, long expectedRevision,
        HandoffChange change, CancellationToken token);
}

// AgentRunner
public AgentRunner(IHandoffStore store, AgentRegistry registry,
    IEnumerable<HandoffRoute> routes, int maxDepth = 1);
```

The new constructor snapshots explicit directional tool permissions. Reject nulls,
nonpositive depth, negative counts, duplicate ordinal pairs, self routes, missing
T01 grants or registrations and collisions with either control name on participating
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
var first = await runner.RunAsync(registry.Get("lead").Definition, thread.Id, "Request review.");
var snapshot = await store.ReadAsync(thread.Id, default);
var active = registry.Get(snapshot.Thread.AgentId).Definition;
await foreach (var item in runner.StreamAsync(active, thread.Id, "Focus on rollback."))
    Render(item);
```

On this runner require a marked thread and the exact effective definition returned
by the registry for its current AgentId. Check at EpisodeAsync admission including
DrainAsync and before enqueue. Use a conditional queue write against the observed
lease and pending inputs. Reject mismatches before mutation (InvalidOperationException).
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
  "historyRuns": 1
}
```

- `transfer_to_agent` requires targetId and brief. historyRuns is an optional
  non-null Int32. Omission selects min(2, route.MaxHistoryRuns). Zero shares no
  runs. Reject negative or above-grant values. Publish only eligible ordinal
  target IDs with their ceilings in the declaration description (JSON encoded).
  Omit the tool at maxDepth or without eligible destinations. Exclude the entire
  active ancestry including self. Root depth is zero.
- `return_to_agent` requires exactly `{"brief":{...}}` with the same five fields.
  Describe the actual outcome and remaining work. No target, history selection,
  frame ID or success flag. Offer only with a live top frame and configured inbound
  route. Pop exactly one level. No general B → A grant is created.
- All six string inputs on transfer and all five on return must be nonblank,
  valid Unicode strings. Use explicit text such as "None" for empty decisions.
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
   valid stack operation and selected prior run references. Require Completed
   with no failure. Stale or duplicate writes throw InvalidOperationException,
   malformed changes throw ArgumentException, with no partial mutation. If pending
   input exists return null without writing. The runner then commits Failed/Rejected
   on the same lease, keeps ownership and pauses the queue for explicit recovery.
   No new model attempt or silent reassignment of the pending input.
5. On success insert the change, set AgentId, complete the source run, increment
   revision once and release the lease atomically. No extra transcript message.
   Populate RunResult.Handoff only from confirmed success. StreamCoreAsync must
   skip its usual final assistant MessageEnded for this case (the result was
   already emitted). Emit one RunEnded and exit EpisodeAsync before automatic
   drain. RunAsync still consumes the same stream. The recipient starts with
   a fresh run ID and budgets when prompted. Completion means the ownership
   request succeeded. It says nothing about completion of the specialist's task.

Queue writes do not advance the run revision. Check emptiness inside step 4.
Enqueue winning first blocks the switch. After publication an enqueue against
the old lease fails even if a subsequent run has started. A fresh prompt must
pass the new owner check. Conditional clear before publication can remove the
conflict. Never combine clear and abort or claim pending work after abort.
Keep steering ahead of follow-up, existing caps and explicit DrainAsync.
Cancellation racing the final publication cannot undo a committed change.
If storage reports an unknown outcome, propagate without RunEnded. Re-read and
reconcile by run and call ID before any new work. Never retry the request.

## Durable ownership and model visibility

Add a nullable root ID to the thread and one append-only change row per switch
(key thread ID + source run ID, matching invocation by run and call ID, ordinal
agent IDs, return flag and ordered shared run IDs as validated JSON). Preserve
existing run positions and message ordinals. No copied transcript, model clients,
workspace, permissions or instructions in change rows. The effective brief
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
the new owner is idle and recovery of the completed run must fail.

Keep the full audit snapshot available to the authorized application. Build a
separate projection for ModelHistory.Select, leaving global ordinals untouched.

- Use only the recipient's registered instructions, selected skills, model,
  middleware, tools and host-bound workspace. No inherited grants, system text,
  parent model session or shared mutable conversation cache. The host must use
  stateless or frame-isolated clients and authorize brief content in tool policy.
  Text can itself disclose sensitive data. Filtering roles cannot prevent that.
- On push select the newest contiguous suffix of earlier completed runs in the
  source frame ending before the control run. Stop at the first incomplete,
  failed or non-text run. Require only user and assistant text, ending with an
  assistant reply. Include at most the requested count, newest first for selection,
  chronological for projection. Never include tool calls, results, imported
  context or the live source run. Freeze actual IDs at commit. Return shares zero.
- Present the entry brief and latest directly returned brief for this frame as
  labeled, untrusted JSON data in model-only user context. Keep them until frame
  exit, replacing the return brief on the next pop into this frame. No invented
  persisted user, assistant or tool messages. Include only this frame's own runs
  using v1 guard filtering and complete call/result pairs. Never flatten a child's
  private conversation into its parent's history.
- Charge instructions, effective declarations, labeled briefs and current input
  first against MaxContextBytes. Reject transfer before dispatch if mandatory
  destination context alone cannot fit. At model time fail with ContextLimit
  before I/O on mandatory overflow. Spend remaining bytes on newest complete
  own runs then frozen shared runs, dropping oldest whole runs. Project selected
  shared history before own history and actual current input last. No access to
  later source edits. Preserve v1 selection on ordinary threads.

## Implementation acceptance matrix

These are future tests. Use scripted IChatClient, gated native tools, recorded
requests and the public runner on **both** stores unless explicitly scoped.

| Scenario | Required observations |
|---|---|
| Lead transfers, human prompts and steers specialist, specialist returns, lead answers | Same thread, distinct runs, exactly one lease, source → target → source on terminal commits only. Check actual model requests, source and target middleware, result IDs, no repeated MessageEnded or synthetic input. |
| Visibility and budgets | Seed unique secrets in instructions, skills, tool output, old turns and other frames. Assert absence at the other client. Verify default, zero, exact cap, over-cap, rewrite, UTF-8 overflow, complete pairs, return brief and fresh repeat visit. |
| Capability checks | Inspect actual ChatOptions.Tools at root, nested and capped depth. Exercise unknown, case mismatch, self, ancestor, ungranted and policy-denied routes, forged source, invalid brief, duplicate fields, mixed batch and denied rewrite. Correlated rejection, zero effect, no switch. |
| Nested and duplicate return | Depth two, pop to immediate owner only. Replay same commit, stale lease, repeated call ID and root return. No double pop. A new call by a restored nested owner is a distinct request. |
| Prompt and queue races | Gate terminal transaction on each side of enqueue, clear, competing start and stale writer. Assert FIFO positions, one winner, no lost input, explicit drain after conflict or abort and progress on another thread. |
| Cancellation and failure | Abort, timeout, early disposal, callback failure and blocked external tool. Assert lease retention, invocation counts, uncertain result, paused queue, no replay. Inject commit failure and lost acknowledgement. Check snapshot against event order. |
| Restore | Recreate runner over same store. SQLite also migrate v1, reopen across processes, crash at Pending, Executing, settled request and committed switch, verify exclusive recovery and rollback. Compare owner, frame history and grants. Reject corrupted state, removed route and v1 bypass. |
| Compatibility | Preserve ConsumerTests, CoreDependencyTests, QueueTests, RestartTests and PiTests. Keep [Pi v1.11.0](pi-protocol.md) fixtures over stdio and WebSocket, one settlement, no new messages or internal IDs. Verify isolated package consumers and terminal stdin with local fixtures. |

Require audited restore, warning-free build, full tests, format, EF model check,
package and terminal checks from [CI](../.github/workflows/ci.yml), exact-head
independent review and owner approval before merge. No dependency changes.
