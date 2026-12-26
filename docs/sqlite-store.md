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
