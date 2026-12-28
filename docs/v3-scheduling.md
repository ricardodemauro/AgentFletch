# AgentFletch V3 scheduling · design draft

For discussion against [main 6b41f6e](https://github.com/ricardodemauro/AgentFletch/tree/6b41f6e6a1c33ca0e3739f06b5c9ef71d5ff49f9).
No implementation or dependency approval. The requirements are Quartz timing,
one registered agent and persistent conversation per schedule, a new run per
admitted awakening, and visible execution history. The contracts below are proposals.

## A daily briefing

An owner assigns **Daily news** to the registered News agent at 08:00 in
America/New_York. The host provisions private root T once. Monday's slot
admits run R1 on T. Tuesday's slot admits R2 on T with the usual bounded
conversation history. Tuesday can refer to Monday's report. A duplicate
notification for Monday still maps to R1. **Run now** on Tuesday is a
separate intentional occurrence on T and leaves Wednesday's time alone.

History can show “08:00 planned · 08:01 fired · waiting for thread” before
there is any run. A finished report links to T and its exact run. If the
agent lacks a permitted news source, show a blocked prerequisite. Use
synthetic headlines for acceptance. Scheduling grants no search or network access.

## Boundaries

```text
Angular Schedules / History --HTTPS--> .NET 10 owner API and host lifecycle
                                             |
                              optional AgentFletch.Scheduling
                            /          |                 \
                  recurrence       app store          dispatcher
                  and planning     and outbox             |
                       |              |              root coordinator
                       |              v                   |
                       +-----> Quartz adapter         AgentRunner --> IChatClient
                               |          |               |       --> native tools
                         ADO tables   ID-only job         +--> existing task tree
                                          |                        and DelegationWorker
                                          +--> record due occurrence, signal dispatcher

    App store = EF Core SQLite schedule rows + existing conversation journal
    Quartz store = separate timer projection, independently committed
```

- The consuming host composes an optional scheduling library over provider-neutral
  persistence, clock, timer and admission interfaces. Keep EF mappings and
  migrations in Storage.Sqlite, Quartz types in the adapter and credentials in
  the host. Core knows only a generic host admission contract. Plain C# callers
  still need no scheduler, web server or DI. Keep [one execution loop](architecture.md).
- [AgentRegistry](../src/AgentFletch/AgentRegistry.cs) resolves immutable
  registrations. Its unrestricted Get is for trusted code. The host filters
  eligible registrations and pins the exact registered ID, root kind and
  model/profile binding. Snapshot a host configuration version covering the
  resolved instructions, skills, tools, grants, workspace policy and limits.
  A missing or changed binding blocks execution until reviewed. Changing
  agent creates a separate schedule. Never snapshot secrets.
- [Conversations](../web/Host/Conversations.cs) uses private catalog markers
  and different coordinators for ordinary, handoff and task roots. The web
  model list is not a universal registry. Add an explicit eligible-binding map.
  Initially provision a dedicated ordinary root and verify catalog ownership
  before activation. A provisioning crash leaves an inactive record to reconcile.
  Never adopt an arbitrary browser-supplied thread or child ID. Give this
  root a distinct catalog marker and a read-only conversation view until a
  shared interactive admission policy exists. Keep PiDispatcher's guard.
- [DelegationWorker](../src/AgentFletch.Workers/DelegationWorker.cs) already
  owns delivery consumers for a delegating runner. Preserve that single binding.
  A bounded host dispatcher submits wakes through the owning coordinator.
  No Quartz job runs a model, tool, prompt or worker loop. On shutdown stop
  new admissions first, join admitted work and surface unresolved leases.

## Durable records and timing

| Record | Identity and evidence |
|---|---|
| Schedule | Stable ScheduleId, owner, AgentId, unique ThreadId, root kind, binding, current revision, state, concurrency version and planning cursor. Provisioning → active ↔ paused → archived. |
| ScheduleRevision | Immutable (ScheduleId, revision), effective boundary, title, bounded host instruction, recurrence, zone, timing and overlap policies, authorization policy reference and limits. Preserve previous revisions. Never store credentials. |
| Occurrence | Stable OccurrenceId, ScheduleId, immutable revision reference, cause, intended slot, resolved UTC, local label, offset and adjustment. Record planned, fired, admitted, started and finished times separately when known. |
| Dispatch and admission | Fenced dispatch claim with generation, attempt and expiry. One immutable admission receipt per OccurrenceId and unique initial RunId, bound to owner, root, actor, revision and input digest. Claims are not receipts. |
| History and outbox | Append transitions and safe reason codes. Keep nullable measured usage and authorized run/task references. Outbox rows carry operation ID, schedule generation and desired timer change. No duplicate messages or raw provider data. |

Unique business keys within a schedule distinguish elapsed slots (anchored UTC
instant), calendar slots (intended local date and time plus zone), and manual
requests (owner-scoped request ID). Preserve the original slot across retries,
DST adjustment, recovery and late firing. Revision is a snapshot, never a
way to mint another admission for an already accounted slot. Reject reuse
of a manual key with different intent. An edit cuts over at a recorded boundary.
Fence stale timer generations, retain admitted history and audit superseded
unclaimed slots. For a same-slot edit before claim, keep the stable occurrence key and append
a new immutable plan version referencing the new revision. Record which plan
it supersedes. Freeze the version at claim. Already claimed slots keep their
intent and are never reassigned.

1. In one app transaction save the revision, advance a bounded planning cursor,
   materialize the next planned occurrence and write desired timer state to the
   outbox. Increment a timer generation for each replacement, pause, resume
   or archive even if the revision is unchanged. Include it in the trigger key. Prefer a one-shot UTC trigger
   per planned slot so preview, scheduling and catch-up share one time calculation.
2. Apply the change idempotently to the persistent Quartz ADO store. Acknowledge
   the outbox only after checking the projected generation. If the process dies
   between commits, reconcile by key. Reconcile startup and periodically even
   without callbacks. Reject stale operations and repair missing or stale timers.
3. The Quartz job carries only schedule, revision and occurrence identifiers.
   Match the trigger key generation against the stored slot, check revision,
   due time and state, then atomically
   mark it due and plan its successor via the same app transaction pattern.
   Duplicate or early signals cannot admit a second run. A lost in-memory signal
   is harmless because dispatch reads durable work. Record a reconciled missed
   slot as such, without inventing a fire time.
4. Run now creates a due manual occurrence transactionally. No mutation of
   periodic cadence. Quartz fire IDs and retry times are diagnostic only.

SQLite first, single host, separate private absolute Quartz database path,
no clustering. Version and back up both schemas. Never run destructive setup
scripts over existing data. [Quartz database guidance](https://www.quartz-scheduler.net/docs/4.x/stores/database/)
describes SQLite limits. Future SQL Server or PostgreSQL adapters must prove
transaction, fencing and recovery semantics separately.

## The admission gap

[AgentRunner](../src/AgentFletch/AgentRunner.cs) currently creates a GUID for
ordinary input and records a User message. [StartRunAsync](../src/AgentFletch.Storage.Sqlite/SqliteAgentStore.cs)
checks a revision and owns the lease but accepts no occurrence key. Calling
RunAsync and saving the returned ID afterwards leaves a crash window. A
delegation DeliveryId or human follow-up is the wrong identity for a timer.

Propose a host-only start on the existing stream loop and an optional atomic
store operation. The host passes a stable admission key (OccurrenceId), immutable
intent digest, expected thread revision, dispatch fence and verified binding.
The runner generates a candidate RunId internally. Persist the host input with
explicit provenance on the run, supply it as bounded run context to ModelHistory,
and show a labeled awakening in History. Do not append a fictitious human
message or promote external content to system instructions. [PiSession](../src/AgentFletch.Protocol/PiSession.cs)
reads `Messages[^1]` for ordinary prompt admission. Bypass that prompt path
for host starts. Test empty history and an earlier assistant reply so neither
an indexing failure nor an echo can occur. Project only authorized stored
messages and keep existing Pi wire types.

- First resolve an existing receipt by owner and key. Identical intent returns
  the recorded run for observation only, even if the thread has advanced.
  Mismatched intent conflicts. Neither result enters the model loop.
- For a new key, reauthorize the registration, unattended grants, limits,
  catalog and effective actor. In one app-store transaction compare the current
  claim, schedule state, policy generation, thread revision, queue, pauses,
  effect holds and lease. Commit a running run, origin, lease ownership,
  admission receipt and occurrence transition together. Enforce unique keys
  at the database. Only the winning live owner may enter the existing loop
  after commit. Keep provider and tool I/O outside the transaction.
- On ambiguous commit, read authoritative evidence on a fresh connection.
  Only proven absence and a fresh fenced claim permit another admission attempt.
  A receipt means observe or recover that run. Unprovable state blocks.
  Claim expiry alone never frees a live owner or authorizes execution.
- Preserve existing checkpoints, paired tool results, cancellation settlement
  and [effect reconciliation](sqlite-store.md). Rebuild stale History from
  committed run state. Never automatically replay uncertain effects or a
  claimed delivery. One admission does not guarantee exactly-once external I/O.

Proposed flow is planned → due → waiting or claimed → admitted → running →
completed, failed, cancelled or interrupted. Skipped, superseded and cancelled
before admission have no RunId. Blocked work shows the reason and required
review. Record cancellation requested separately until settlement. Pause stops
future dispatch. Cancel targets an exact occurrence and, if admitted, its
verified active run. Archive removes future timers and retains history.

For handoffs, wait until the assigned owner returns. Never take over the
recipient's turn. For [linked and detached roots](t05-durable-tasks.md), require
equivalent atomic admission inside the task-tree decision and persistence
boundary before enabling them. Preserve original-owner queues, recovery holds
and delivery receipts. Link follow-on runs and tasks separately. A completed
initial run may leave work outstanding. Show that distinction explicitly.

## Time and policy choices for Ricardo

Use one backend recurrence function for the next five previews, planned rows,
reconciliation and history. Elapsed intervals use anchor UTC + N × duration,
independent of completion. Daily or weekly recurrence uses local time, selected
weekdays and an explicit named zone. Persist resolved instants and offsets.
Show zone-rule changes before revising future slots. Never reinterpret history.

| Open decision | Recommendation and trade-off |
|---|---|
| Busy thread | Keep only the latest pending scheduled wake. Mark displaced slots superseded with a link. Skipping loses freshness. Queueing all preserves every slot but can create a costly backlog. Never coalesce human input, manual requests or task notices. |
| Host down or timer late | Decide a lateness threshold and catch-up window separately. Prefer one recent catch-up and audit older misses as skipped. Bound scans and dispatch. Decide whether pause/resume drops outstanding unclaimed work and whether Run now is allowed while paused. |
| Time zones and DST | Prefer IANA zones, first valid instant after a gap and the earlier instant once on a repeat. Confirm mapping, collision handling and whether owners instead want skip or preserve minutes. |
| Permissions | Decide eligible agents, unattended tools, spend caps, who can view past runs and whether sign-out affects the grant. Prefer explicit revocable host grants, default deny, recheck before dispatch and effects. Decide whether to support existing roots later. |

The rolling [Quartz 4.x clock guide](https://www.quartz-scheduler.net/docs/4.x/triggers/time-zones/#when-the-clocks-change)
describes missing 02:30 becoming 03:00 for fixed Cron and 03:30 for Recurrence.
This is a reason to test the exact candidate, not a selected policy.
Review [v4.10.1 occurrence handling](https://github.com/quartznet/quartznet/blob/v4.10.1/src/Quartz/JobExecutionContextOccurrenceExtensions.cs)
for recovery and manual firings. Before adding packages verify the exact
Quartz 4.10.1 artifact against the [tagged project](https://github.com/quartznet/quartznet/blob/v4.10.1/src/Quartz/Quartz.csproj),
which targets .NET 10 and 11. Check SQLite provider, serializer and host
needs. Inventory exact direct and transitive versions, licenses, notices,
vulnerabilities, footprint and alternatives for explicit owner approval.
No package selection or compatibility claim is made here.

## Owner API and Angular

Proposed relative routes under `/api/schedules`. List and create at the
collection, preview at `POST /preview`, read and edit at `/{id}`, and POST
`pause`, `resume`, `archive` or `run-now` under that ID. Return an occurrence
reference on accepted Run now, never an early success result. Provide paged
`GET /{id}/occurrences`, detail by occurrence ID and a scoped cancel action.
Use expected versions for stale edits and actions, stable request IDs for
manual admission, owner session, same-origin and XSRF checks. Reauthorize
every link. Hide foreign roots and private child transcripts. No Quartz
admin endpoints. Keep existing Pi chat events and WebSocket semantics.

- **Schedules** shows agent, recurrence, zone, state, next wake and last
  outcome. A mobile card opens editing, next-five preview, pause and Run now.
- **History** filters by schedule, agent, time, cause and status. Show planned
  versus actual times, safe errors, measured usage or unknown, and task
  progress separately. Open the authorized thread at the run when available.
  Reload from durable state. Polling never drives execution.

## Reviewable milestones and acceptance gates

1. **Time and identity.** Fake clock, independent expected UTC vectors for
   intervals, daily and weekly, spring gap, autumn repeat, clock rollback and
   edits. Next five match materialized slots. Compare exact Quartz behavior
   only after dependency approval.
2. **Persistence and admission.** Real SQLite restart at each commit boundary,
   two competing claimants, stale generation, manual duplicate and conflicting
   keys, human race, revoked grant and ambiguous commit. Two different dates
   yield one thread and two runs. A replay yields one receipt and no new call.
3. **Timer projection.** After package review, test disposable ADO tables,
   lost and duplicate callbacks, crash after projection before acknowledgment,
   host downtime, busy policies and pause/cancel races. Reconcile without
   duplicate admission. Verify no private payload enters Quartz.
4. **Runtime safety.** Mock model and gated tools prove owner and queue order,
   handoff return, cancellation, shutdown and uncertain-effect quarantine.
   Keep unsupported root kinds disabled until their own crash tests pass.
5. **Published application.** Drive the Angular/.NET artifact with Chromium
   desktop and phone layouts. Preview, save, disconnect, advance a fake clock,
   reconnect, inspect both runs, race two tabs, pause and Run now. Verify
   denied roots, safe projections and no duplicate effects. Require independent
   review, package checks and unchanged Pi parity on the exact head per slice.
