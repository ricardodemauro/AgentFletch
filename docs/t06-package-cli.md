# T06 · Package-only delegation CLI

Design for [#48](https://github.com/ricardodemauro/AgentFletch/issues/48)
under [#42](https://github.com/ricardodemauro/AgentFletch/issues/42).
Base [c47c9f58d375dec7527f81ae2bbf2a7a2145c6e2](https://github.com/ricardodemauro/AgentFletch/actions/runs/52022190606).
Independent design and API review passed at [3d76ad8](https://github.com/ricardodemauro/AgentFletch/commit/3d76ad8f830a39f66ebd0faaaa3935427ed21c11).
See the [console guide](../samples/Delegation/README.md) for implementation and test commands.
The original design below remains the acceptance checklist.

## One local application

Add a separate .NET 10 console consumer alongside [Terminal](../samples/Terminal).
Proposed launcher `python3 scripts/delegation.py` prepares an isolated build and
prints the runnable `dotnet "<path>/Delegation.dll"` command. Start a private
disposable SQLite session, print its root ID and support `--open ROOT` within
that session for delegation restart. Document cleanup. Offer synthetic prompts
for transfer, linked review, continued review and detached work. Local stdin
controls show status, opt into observation, release fixture gates, cancel a
specific task, abort the parent, resume and quit. Keep input responsive while
work runs. Reject invalid selections without mutating state. No child console.

Use [verify-packages.py](../scripts/verify-packages.py) to pack the clean current
SHA once per verification into an empty feed. Stage only reviewed CLI and mock
sources outside the checkout. Reference AgentFletch, Storage.Sqlite and Workers
at the existing exact local version, plus Terminal's approved adapter pins
(Microsoft.Extensions.AI.OpenAI 10.11.1, OpenAI 2.14.0) and ASP.NET shared
framework for the fixture. Keep Protocol in the existing transport consumers.
Verify commit metadata, package contents, nuspec edges, licenses, assembly
references, source mapping, cold private cache, exact resolved assets and
byte equality to feed. Inspect evaluated compile inputs and references. Fail
on project references, copied library code, direct DLLs, friend access,
reflection bypasses, internal hooks or SQL manipulation. No pin changes.

Reuse [ChatServer](../tests/AgentFletch.ChatFixture/ChatServer.cs) and
[Loopback](../tests/AgentFletch.ChatFixtureTests/Loopback.cs) for real loopback
HTTP/SSE through IChatClient. Extend the fixture's fixed Lima arguments and
call ID with optional per-step split JSON and unique IDs, preserving defaults.
Route from received messages and correlated tool results, including actual
question IDs. Reject unexpected requests. Check outbound arguments/results
and count actual typed C# lookup and private marker-file invocations independently
of scripted text. No provider credentials, live calls or hosted agent service.

## Ownership and access

Open SqliteAgentStore and compose one [AgentRunner.CreateDelegating](../src/AgentFletch/Delegation.cs)
with registered definitions, explicit grants, bounded routes, history and limits.
Use CreateHandoffRootAsync for [transfer](t02-handoff.md) and CreateThreadAsync
for [linked](t03-linked-delegation.md) and [detached](t04-detached-workers.md)
work. Keep root modes separate. Fully consume StreamAsync on the human root.
For concurrent linked destinations keep consuming WaitForHostWorkAsync hints
with bounded, tracked dispatch per destination. Use DeliverAsync for eligible
pure linked IDs and DrainReadyAsync for null IDs. Recheck stale hints without
spinning. Only DelegationWorker drives detached subtrees and their wakes.
StartAsync after inspection, monitor Completion, join waits and streams, check
StopAsync for unresolved runs and await disposal. Surface faults and reconcile
before replacement. Never implement a second execution loop.

Default output shows parent-visible status, questions and results. Trusted
application code uses ReadTasksAsync and ReadAsync for correlation and checks.
Keep the session's authorized roots and observation grants private. Verify
root ownership and explicit permission for the exact TaskLink triple before
issuing a handle, reauthorize every display and drop it on revocation or exit.
IDs alone confer no authority. Expose only the following [existing surface](../src/AgentFletch/Delegation.cs)
to the read-only view via a trusted factory.

```csharp
// AgentRunner
public ValueTask<ITaskObservation> ObserveAsync(Guid rootThreadId, Guid taskId,
    Guid childThreadId, CancellationToken token = default);
// ITaskObservation
ValueTask<TaskObservation> ReadAsync(CancellationToken token = default);
// Snapshot
public sealed record TaskObservation(Guid TaskId, Guid ChildThreadId,
    DelegationStatus Status, TaskQuestion? OpenQuestion, TaskOutcome? Outcome);
```

Both issuance and reads check the stored relationship. Reads are snapshots
and may miss intermediate states. The app controls authorization, including
sensitive question and outcome text. Keep runner, ledger, transcripts, recovery
evidence and mutation controls out of the view. Authorize cancellation
separately. No library or schema change identified. If a package-only scenario
fails, isolate it and seek narrow design review before changing a library.

## Acceptance through the shipped console entry point

Proposed `python3 scripts/delegation.py --test` drives the same Release DLL
over stdin with bounded deadlines, explicit gates and fresh state per case.
Compare real terminal output, HTTP requests, effect counts and public durable
snapshots. Assert causal order within runs and delivery edges, allowing sibling
interleaving. Distinguish worker receipts from streamed events. Fail on missing
or duplicate outcomes, leaked output, timeouts or unexpected process exits.

| Case | Required evidence |
|---|---|
| Transfer | Model calls transfer_to_agent then return_to_agent with structured briefs. Show lead → specialist → lead on one thread, successive run IDs, one owner, scoped context and a single terminal event per run. Reject a competing prompt while leased. |
| Linked | Omit continue_parent on delegate_task. Show released parent lease and no independent continuation. Child ask_parent wakes parent. Relay human input through the parent and answer_child with delivered task/question IDs. Resume the same task and child thread in a new run. Deliver one correlated result. With continue_parent true, prove parent progress before releasing the child. |
| Detached | Use detach_task, finish parent before child, then observe later clarification and result wakes. Hold parent busy and verify queued notification before admission. Correlate task, distinct thread, run, call, and delivery IDs. Match each receipt by delivery ID, receiving run ID and terminal status. With automatic wake disabled use SetWakeAsync and RequestWakeAsync for the pending delivery. |
| Concurrency and abort | Gate two detached siblings simultaneously with worker concurrency two. AbortLinkedAsync during active parent work leaves both alive. CancelDetachedAsync by authorized task ID affects only one. Check actual settlement and effects, let sibling finish while paused, reconcile and explicitly DrainAsync before expecting parent delivery. |
| Isolation | Exercise both modes with observation off and on. Change a sibling and foreign root. Reject substituted IDs and revoked access without disclosure. Verify scoped reads cannot prompt, enqueue, drain or attach Pi to children. Check actual runner and adapter rejection separately from UI denial. |
| Restart | Exit with a pending notice. In a new OS process reopen the same directory, recreate policy, authorize and AttachTaskRootAsync, inspect runs and holds before dispatch. Verify one admission. Separately kill at the admitted backlog result. Reopen, confirm exit and local effects, interrupt the original receiving run and explicitly resume. Reopen again and verify the same spent receipt, one lookup marker and no second admission. |
| Uncertain effect | Kill only the disposable CLI after a child flushes one marker while Executing and before return. Confirm exit, inspect the abandoned run, quarantine or reconcile externally and follow [operator recovery](sqlite-store.md#recovering-a-marked-run) with retained observation and operation ID. Require Interrupted, one marker and no replay after reopen. Leave unresolved holds blocked. Cancellation cannot undo an effect. |

## Evidence and review gate

Run [CI](../.github/workflows/ci.yml) on the exact head including audited
restore, warnings-as-errors build, full tests and CoreDependencyTests, format,
EF pending-model check, migration/reopen tests and isolated package verification.
Add the CLI gate to current package verification, sharing the pack. Preserve
[terminal.py --test](../scripts/terminal.py) at its frozen candidate and
compare all 223 ordered records over actual stdio and WebSocket. Retain
current-package transport checks. No new [Pi](pi-protocol.md) messages or
child stream. Record SHA, tool versions, counts, skips, elapsed cost, artifact
hashes and sanitized actual CLI transcript. Capture a real terminal recording
when safe. Distinguish automated stdin, manual runs and untested paths.

Require independent full V2 architecture and exact-head code/test review.
Trace ownership, permissions, limits, I/O and transaction boundaries,
cancellation, disposal, restart, dependency direction and transport isolation.
Review cohesion, duplication, assertions, race determinism and runtime cost.
Prefer a few end-to-end cases over repeating store matrices. Preserve existing
tests. Record severity, location, evidence, remedy and regression per finding.
Fix blockers, independently re-review and verify exact PR CI before owner
approval and exact main CI after any authorized merge.

Local artifacts only. SQLite uses trusted local locks and serialized writes.
Worker concurrency is per runner. Root scans, retained history and receipts
grow with workload. No distributed scheduling, memory service, throughput
guarantee, publication, tag or deployment.
