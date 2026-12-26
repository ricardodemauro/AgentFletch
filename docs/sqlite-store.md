# Local SQLite conversations

Reference `AgentFletch.Storage.Sqlite`. Supply a dedicated private directory under
an application-controlled local path, and retain the thread ID in your application.

```csharp
using AgentFletch;
using AgentFletch.Storage.Sqlite;

var directory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "MyApp", "conversations");
var store = await SqliteAgentStore.OpenAsync(directory, token);
var runner = new AgentRunner(store);
var thread = await runner.CreateThreadAsync(agent.Id, token);
var result = await runner.RunAsync(agent, thread.Id, "Hello", token);

var reopened = await SqliteAgentStore.OpenAsync(directory, token);
var history = await reopened.ReadAsync(thread.Id, token);
```

Open applies EF Core migrations to `agentfletch.db`. Initialize before serving
traffic. Reuse the same store instance for every write of a given run. Other
instances can read consistent snapshots and start independent runs. The
[conversation contract](in-memory-store.md) applies. Each write uses a fresh
connection. SQLite serializes writes, and EF checks both the original revision
and active run ID. No SQLite transaction spans model or tool work. SQLite calls
may block synchronously under contention. Cancellation cannot undo a commit.

## Files and confidentiality

- Use one local filesystem with working SQLite and .NET exclusive file locks.
  Keep the directory, all ancestors and sidecar files under trusted control.
  Never rename, delete, replace, alias or copy a live database or its lease files.
  Shared network storage, disabled file locking and untrusted writers are unsupported.
- On Unix the store creates a private directory (0700) and database (0600),
  rejects group or other access, and refuses links at those two paths.
  On Windows provision a private directory with a user-only ACL before opening.
  The store relies on inherited Windows permissions.
- The database and backups are plaintext. Use encrypted storage as needed.
  Only application records and typed message blocks are stored. Credentials,
  provider objects and hidden metadata have no fields in the schema. Exclude
  secrets from agent IDs, prompts, visible replies, tool inputs and results
  before submitting them. The adapter preserves those values verbatim.

## Operator recovery after a process exit

Opening a store never resumes a run or expires a lease. A durable active run
blocks replacement. During normal operation the owner also holds an exclusive
empty `agentfletch-<run-id>.lease` file until terminal publication. File age
and existence alone say nothing about liveness. A failed checkpoint can leave
the owner holding that handle. Stop the original process before recovery.

1. Stop new traffic and confirm exclusive control of the directory. Verify that
   the original owner is gone and that any external work has settled or been
   safely quarantined. Process death cannot prove a remote effect stopped.
2. Read the snapshot for the application's saved thread ID. Inspect outstanding
   invocations and reconcile with the external system. If safety is unclear,
   leave the thread blocked.
3. Explicitly interrupt the observed run with its observed revision.

```csharp
var state = await reopened.ReadAsync(threadId, token);
if (state.Thread.ActiveRunId is Guid runId)
{
    await reopened.RecoverInterruptedRunAsync(
        threadId, runId, state.Thread.Revision, token);
}
```

Recovery requires exclusive access to the run's lease file. A live handle,
changed owner or stale revision prevents recovery. Inspect the latest state
after any failure. Recovery pairs pending calls with rejection results and
executing calls with uncertain error results. Already committed results remain
unchanged. Those updates, interruption and lease release commit together.

There is no automatic retry, resumption or exactly-once guarantee for external
effects. Only start a new turn after deciding how to proceed. A model can propose
a similar action in a new run, so guard sensitive tools with application-level
authorization and idempotency checks.

Inspect `PendingInputs` before continuing. SQLite retains distinct Pending,
Claimed and Cleared rows, using a monotonically increasing position per thread.
Claimed input already belongs to the transcript and cannot be cleared or claimed
again. Opening and recovering leave pending positions untouched. Explicitly
[drain or clear](streaming.md#steering-and-follow-up) after reconciliation.
Queue text and command correlation are sensitive plaintext too.

## Adding another EF Core provider

SQLite is the first durable implementation. For a different database, start a separate adapter
that references core and the approved EF provider. Implement [IAgentStore](../src/AgentFletch/Conversation.cs)
for the runner and [IQueuedAgentStore](../src/AgentFletch/InputQueue.cs) for Pi or queued work.
Pass the instance to AgentRunner and PiDispatcher through their constructors.

1. Use [ConversationDb](../src/AgentFletch.Storage.Sqlite/ConversationDb.cs) as a mapping reference.
   Give the new provider its own context, design-time factory and migration history. Verify its
   UTC representation, key lengths, filtered unique index for one active run and ordered
   message, invocation and queue constraints against a real database.
2. Compare revision and active owner in each run transaction. Serialize queue mutations with
   the observed queue and QueueCondition. Commit intent before external I/O, then pair results
   with transcript updates. Never retry external effects on a transaction conflict.
3. Replace SQLite file ownership with a provider-specific exclusive ownership and recovery
   mechanism. Prove a stale writer cannot commit and the old executor is stopped or quarantined
   before recovery. A timestamp alone cannot establish that a tool stopped.
4. Port the [integration cases](../tests/AgentFletch.IntegrationTests) to disposable databases
   with independent connections and processes. Include migration drift, stale writes, competing
   starts, rollback, queue races and death around tool execution before enabling the adapter.

Changing only UseSqlite would leave SQLite-specific locking, SQL and migration assumptions.
No second provider is implemented or tested.

## Durable delegation

Use the same private directory and store as for conversations. Stop all old
writers and back up offline before upgrading. Open applies the DelegationTasks
migration to the existing database and checks its schema. Old binaries must
never write to an upgraded store. Do not modify the schema, remove history
or use general conversation recovery on a delegation thread. EF rejects a
downgrade across DelegationTasks. To roll back, stop all writers and restore
the entire pre-upgrade backup after accounting for any later external effects.

Start with the [registered agents](v2-design.md) and the same routes, limits
and grants on each restart. Keep a trusted mapping from application users
to authorized root IDs. For an existing root, after verifying access, use

```csharp
var store = await SqliteAgentStore.OpenAsync(directory, token);
var runner = AgentRunner.CreateDelegating(store, registry,
    linked: [new LinkedRoute("lead", "reviewer")],
    detached: [new DetachedRoute("lead", "reviewer")]);
await runner.AttachTaskRootAsync(rootId, token);
var state = await store.ReadTasksAsync(rootId, token);
var holds = await runner.InspectTaskEffectHoldsAsync(rootId, token);
```

Create a new root once with CreateThreadAsync and save its ID. Attach only
to existing roots of the same factory. Opening, attaching and reading never
claim work. Inspect the root and each child via ReadAsync before resuming.
For safe pending work follow the [worker and host loop](t04-detached-workers.md#host-readiness).
Use DeliverAsync for pure linked work. The optional worker drives detached
subtrees. Its concurrency bound applies to one runner. SQLite serializes
competing admissions across processes. A receipt permanently spends a
delivery even if authorization failed or no output arrived. Use the receiving
RunId to inspect its outcome. Never replay a consumed notification.

### Lost write acknowledgements

For a queue or checkpoint commit the adapter checks its exact operation on
a new connection. A confirmed enqueue, clear, steering claim or transcript
checkpoint returns the original result even if a later transaction changed
the queue. On SqliteTaskWriteException retain its Write key. A null Committed
value means proof was unavailable. After storage recovers, call
`await store.ProveTaskWriteAsync(error.Write, token)` to check the same
operation. A mismatch or failed read still requires investigation. Do not
retry blindly. Even confirmed Executing after lost acknowledgement cannot
authorize a tool call. Inspect the run and follow the recovery procedure.

For a runner enqueue or clear with unknown outcome, the affected local root
parks fresh work and automatic steering. An existing owner can still settle.
A direct proof lookup alone leaves that fence in place. Join streams and
queue writes, dispose the worker if bound, then call
`await runner.ReconcileTaskDispatchAsync(token)`. The runner checks the
retained operation and reloads the current queue. Retry reconciliation
after a failed read. Inspect the remaining inputs and drain eligible work
once. Other processes have their own local fences.

### Recovering a marked run

Stop affected ingress and dispatch. Keep evidence of external reconciliation
in the application. For each abandoned run independently, confirm process
exit and settle or safely quarantine external effects. A timeout or a quiet
process proves neither. If unsure, keep the lease and leave the root blocked.
Use a fresh operation GUID per decision. Retain the exact observation and
operation ID before calling recovery so a lost response can be checked.
Operation IDs are unique across all roots and write kinds in one store,
including in memory. An identical clearance or recovery retry returns the
original outcome. Reusing that ID for a different observation, root or kind
is a definitive conflict. It leaves the existing decision intact.

```csharp
var observed = await runner.InspectTaskRunAsync(rootId, threadId, token);
// After operator verification, with the saved operation ID
var interrupted = await runner.RecoverTaskRunAsync(observed, operationId, token);
```

A live lease or stale observation prevents interruption. Inspect again after
a conflict. Recovery pairs outstanding calls and records Interrupted. It
never starts a replacement. Stop requested after an Executing checkpoint
is cooperative. The call may still begin. Treat it as potentially effective.

On either store, any unresolved effect holds fresh work for its entire root.
InspectTaskEffectHoldsAsync lists affected runs. After each run is terminal,
verify external safety, then use ClearTaskEffectHoldAsync with that observation
and a new operation ID. Repeat the identical request after a lost response.
Refresh observations between clearances. The last clearance restores normal
eligibility. It leaves historical uncertainty and any root pause intact.
Explicitly enumerate DrainAsync after reconciling a paused root, even when
the queue is empty.

For a faulted worker, join streams, record all reported IDs and dispose the
worker, handling any disposal failure. Use ReconcileTaskDispatchAsync before
binding a replacement on the same runner. This checks proof for local runs.
It cannot release live owners or settle external effects. Keep the original
runner for in-memory roots. SQLite also permits a fresh runner after recovery.

The initial adapter retains evidence and reads a complete tree for a changed
root. Account for growing plaintext history, frozen context, delivery text
and evidence when provisioning the directory. See [T05](t05-durable-tasks.md)
for the transaction rules, failure cases and independent process tests.
