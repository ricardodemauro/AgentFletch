# Conversation storage contract

Use one `InMemoryAgentStore` instance for conversations that should share storage.
Pass it to `new AgentRunner(store)` and use `CreateThreadAsync(agent.Id, token)`.
The store retains only the agent ID. A thread starts at revision zero with empty
history, no lease and no pending inputs. Discarding the instance loses its state.

- Read a single immutable snapshot with `IAgentStore.ReadAsync`. Messages have
  contiguous zero-based ordinals across runs within a thread. Runs appear in
  acceptance order, each with its latest counters and status.
- Pass a fresh `Created` run with zero counters and the observed thread revision
  to `StartRunAsync`. Acceptance records it as `Running`, acquires the lease and
  appends one UTC-stamped user message with the exact input in one operation.
  Run IDs are unique across the store, including finished runs.
- Use the returned revision for the next write. Each successful start or commit
  advances it once, regardless of batch size. A running checkpoint preserves
  the lease. Only that thread's active run can commit, with unchanged input,
  nondecreasing counters and consecutive assistant or tool messages starting
  at the snapshot's message count. Empty batches are valid.
- A stale revision, busy thread, reused run ID or missing lease throws
  `InvalidOperationException`. Unknown threads throw `KeyNotFoundException`.
  Invalid records or batches throw an argument exception. Rejection leaves
  history, counters, revision and lease intact. Cancellation observed before
  publication aborts the write. Cancellation racing publication cannot undo it.

## Settlement and history

A terminal commit is the runner's assertion that outstanding work has settled
or been safely quarantined. The store cannot observe external execution.
Keep the lease while cancellation or timeout is pending. After settlement the
runner must use a usable token for the final write. The final batch, status
and lease release become visible together. No further updates to that run are
allowed. Every outcome retains the accepted input and all committed messages.

| Outcome | Meaning |
| --- | --- |
| Completed | The runner finished successfully. |
| Failed | Execution ended with an error. Only this status can carry a failure kind. |
| Cancelled | Cooperative shutdown settled. External effects may remain. |
| Interrupted | Execution stopped with an uncertain outcome. Do not automatically replay work. |

The [SQLite adapter](sqlite-store.md) implements these same operations with short
transactions, revision and owner predicates, unique run IDs and unique
(thread ID, ordinal) keys. Pending steering and follow-up inputs have a
thread-local FIFO position and optional command correlation. The snapshot
reserves this empty collection for future atomic acceptance and claim operations.
Queue processing is deferred. Durable recovery applies only to SQLite.

## Tool checkpoints

A running assistant commit appends each complete call as a pending
`ToolInvocation` in `ThreadSnapshot.Invocations` and advances the run's tool
counter by the number of calls. The store rejects duplicate IDs within a run.
`BeginToolAsync` checks the lease and revision and moves only the first
outstanding pending call to executing. Await this write before invoking a tool.
No store lock spans external work.

Each tool message must match the next outstanding call by ID and name.
The same commit records the result, timestamp and status. A pending call can
only receive a rejection. An executing call becomes succeeded or, on error,
uncertain. A new assistant message or terminal commit requires every previous
call to be paired. A failed checkpoint write propagates to the caller. Never
assume an outstanding executing record is safe to replay.
