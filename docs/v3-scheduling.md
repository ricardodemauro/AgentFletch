# AgentFletch V3 scheduling · implementation plan

Based on the [V2 handoff](v2-handoff.md) at [e405730](https://github.com/ricardodemauro/AgentFletch/tree/e405730bf51bb53379e064e7319def9384a42d14).
S01–S05 are isolated from application startup. Quartz 4.10.1 is approved for the optional adapter only. The requirements are Quartz timing,
one registered agent and persistent conversation per schedule, a new run per
admitted awakening, and visible execution history. Unimplemented contracts remain proposals.

## Confirmed scheduling decisions

- **Queue only the latest awakening.** While a thread is busy, keep at most
  one due scheduled occurrence for that schedule that has neither a claim
  nor an admission. Keep the latest by intended time, even when callbacks
  arrive out of order. Record each displaced slot as superseded in History
  with a link to its replacement. Never displace claimed or admitted work.
  Run now requests, human messages and delivery notices remain independent.
- **Every scheduled execution has a configurable timeout, default 20 minutes.**
  The deadline mechanics below are proposed. Busy-thread handling does not
  decide what to do with missed slots while the host is offline.

## A daily briefing

An owner assigns **Daily news** to the registered News agent at 08:00 in
America/New_York. The host provisions private root T once. Monday's slot
admits run R1 on T. Tuesday's slot admits R2 on T with the usual bounded
conversation history. A stable thread does not guarantee Monday's report still fits Tuesday's model context. A duplicate
notification for Monday still maps to R1. **Run now** on Tuesday is a
separate intentional occurrence on T and leaves Wednesday's time alone.

History can show “08:00 planned · 08:01 fired · waiting for thread” before
there is any run. A finished report links to T and its exact run. If the
agent lacks a permitted news source, show a blocked prerequisite. Use
synthetic headlines for acceptance. Scheduling grants no search or network access.

Accept first with a synthetic local briefing and a tool-free test agent. The
[V2 evidence gaps](../web/README.md#v2-delivery-acceptance-record) remain open,
including linked and detached live delivery and verified retrieval. Revised
Skill Author proposals have scripted coverage only.

A later **Bytes** pilot needs separately approved read-only access to stable
publication records, bounded by date, count and bytes. Match canonical item ID
and published revision against independent source evidence. Suppress repeat
items and allow a follow-up only for a verified material change with a link
to the earlier publication. Hold uncertain or incomplete comparisons for
review. Never infer novelty from missing context. No publishing permission.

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
| ScheduleRevision | Immutable (ScheduleId, revision), effective boundary, title, bounded host instruction, recurrence, zone, timing policy, execution timeout, authorization policy reference and limits. Preserve previous revisions. Never store credentials. |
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

## Atomic admission

[AgentRunner](../src/AgentFletch/AgentRunner.cs) currently creates a GUID for
ordinary input and records a User message. [StartRunAsync](../src/AgentFletch.Storage.Sqlite/SqliteAgentStore.cs)
checks a revision and owns the lease but accepts no occurrence key. Calling
RunAsync and saving the returned ID afterwards leaves a crash window. A
delegation DeliveryId or human follow-up is the wrong identity for a timer.

Use a host-only start on the existing stream loop and an optional atomic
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

Check thread eligibility before claiming and recheck at admission. Keep busy
slots unclaimed so repeated dispatch attempts cannot defeat coalescing.
A restart never authorizes replay of an admitted run.

Proposed flow is planned → due → waiting or claimed → admitted → running →
completed, failed, cancelled, timed out or interrupted. Skipped, superseded and cancelled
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

## Proposed execution deadline

At admission, atomically persist the revision's timeout, admission instant
and UTC deadline with the receipt. Apply the same rule to Run now. A wake
due at 08:00 and admitted at 08:07 with the default expires at 08:27.
Queue wait costs no execution time. Restart at 08:24 leaves at most three
minutes for eligible work. Neither a restart nor a schedule edit resets it.

- Measure elapsed time with a monotonic clock while running. On recovery
  use the persisted deadline and fail closed on clock uncertainty. Recheck
  remaining time before every model request, tool effect, handoff, child
  admission and continuation. Pass the remaining budget and cancellation
  signal through each boundary. Preserve tighter agent and operation limits.
  [RunLimits](../src/AgentFletch/AgentDefinition.cs) currently defaults to
  two minutes per run. Show any shorter effective limit in the editor.
  A run-local timeout alone cannot enforce the occurrence deadline.
- Bind schedule-owned descendants to the occurrence and its deadline. At
  expiry stop new work, signal cancellation and explicitly call
  [CancelDetachedAsync](../src/AgentFletch/Delegation.cs) with the verified
  root and each outstanding schedule-owned task ID. Parent abort alone still
  leaves detached work alive. Leave unrelated tasks and notices untouched.
- Record **Timeout requested · pending settlement** durably. Keep the lease
  while an operation ignores cancellation. Permit settlement and evidence
  writes, but fence off new model and tool dispatches. Already dispatched
  operations can still produce effects after cancellation. Preserve safe partial
  results and unresolved effect holds. Recovery must never retry an uncertain
  effect. Show **Timed out** only after the affected work has settled.
  If settlement cannot be proved, show blocked recovery and keep the hold.
  A previously completed run retains its own outcome even if a child times out.

### #158 implementation and acceptance order

1. Save bounded catch-up and clock choices. Check New York spring and autumn
   previews in a browser in another zone and round-trip an existing zero.
2. Persist an owner grant for the exact root, revision, scripted registration,
   causes and budget. Prove stale operations, expiry, revocation, pause,
   restart and ambiguous operations cannot authorize another model call.
3. Connect the paired controls to an isolated scripted application using
   Quartz one-shot projections. Prove logout independence, explicit cancel,
   recovery without duplicate admissions and clean shutdown in the browser.
   No live registration or external effects are approved.

## Owner-approved operating policy · 31 December 2026

Use one backend recurrence function for the next five previews, planned rows,
reconciliation and history. Elapsed intervals use anchor UTC + N × duration,
independent of completion. Daily or weekly recurrence uses local time, selected
weekdays and an explicit named zone. Persist resolved instants and offsets.
Show zone-rule changes before revising future slots. Never reinterpret history.

| Policy | Approved behavior |
|---|---|
| Missed while active but offline | At reconciliation consider only the latest due slot within a configurable lookback (0–1440 minutes, default 60 inclusive, zero disables catch-up). Record older misses as skipped, using bounded range records for long outages. Never include slots before activation, from a paused interval or already accounted by the cursor. Busy-thread coalescing still applies separately. |
| Pause and manual work | Pause fences new claims and admissions. Audit outstanding unclaimed slots as skipped. Hold claimed work for explicit resolution. Resume from a new boundary without catch-up for the pause. No implicit cancel or resume. Allow owner-only Run now on active schedules with independent idempotency and the same safety gates. |
| Time zones and DST | Use installed IANA zone IDs. Default to the first valid wall minute after a gap and earlier UTC instant once on repeat. Also preview skipping gaps or choosing the later repeat explicitly. Reject unknown rules and unresolved collisions. |
| Permissions | Start with no unattended authority. Require a separately issued, expiring owner grant per binding with explicit operations, time and spend limits. Recheck at claim, admission and each effect. Never reuse a browser session, interactive [plan], Workspace Editor decision or Skill Author reservation. Sign-out ends the session only. Revocation and expiry fence new effects. An edit or new grant must never inherit earlier authority. |

S01 is pure calculation. Pass explicit rules, policy and instants. No defaults
become active by previewing. Return five slots strictly after the supplied
instant. Use whole-minute periods anchored to a UTC instant, or one local
minute on each selected weekday (all seven for daily). Preserve intended
wall labels separately from resolved UTC. Scope each key to the schedule.
For recovery intersect the latest due candidate with the exclusive cursor
and inclusive window through now. Never scan unbounded history. The later
ledger owns skipped ranges, revision boundaries and claim state. Split
reconciliation at edits. Keep persisted instants unchanged after zone updates.
Use a bounded transition search and refuse unsupported dates or gaps rather
than guessing. A pure preview cannot authorize dispatch.

The rolling [Quartz 4.x clock guide](https://www.quartz-scheduler.net/docs/4.x/triggers/time-zones/#when-the-clocks-change)
describes missing 02:30 becoming 03:00 for fixed Cron and 03:30 for Recurrence.
This is a reason to test the exact candidate, not a selected policy.
Review [v4.10.1 occurrence handling](https://github.com/quartznet/quartznet/blob/v4.10.1/src/Quartz/JobExecutionContextOccurrenceExtensions.cs)
for recovery and manual firings. The optional adapter projects one-shots
from the ledger so Quartz never selects a wall-clock policy.

## Owner API and Angular

Proposed relative routes under `/api/schedules`. List and create at the
collection, preview at `POST /preview`, read and edit at `/{id}`, and POST
`pause`, `resume`, `archive` or `run-now` under that ID. Return an occurrence
reference on accepted Run now, never an early success result. Provide paged
`GET /{id}/occurrences`, detail by occurrence ID and a scoped cancel action.
Use expected versions for stale edits and actions, stable request IDs for
manual admission, owner session, same-origin and XSRF checks. Repeat session checks after body binding as in [thread creation](../web/Host/Program.cs). Reauthorize
every link. Hide foreign roots and private child transcripts. No Quartz
admin endpoints. Keep existing Pi chat events and WebSocket semantics.

- **Schedules** shows agent, recurrence, zone, state, next wake and last
  outcome. A mobile card opens editing, next-five preview, pause and Run now.
  The editor accepts a positive timeout in minutes and defaults to 20.
- **History** filters by schedule, agent, time, cause and status. Show planned
  versus actual times, deadline, timeout request and settlement times,
  superseded slots, safe errors, measured usage or unknown, and task
  progress separately. Open the authorized thread at the run when available.
  Reload from durable state. Polling never drives execution.

## Reviewable milestones and acceptance gates

Each issue follows the previous one. Require independent review and exact
green CI per slice. The package gate can delay S05 without blocking S01–S04.

### [S01 · Time, identity and preview](https://github.com/ricardodemauro/AgentFletch/issues/153)

The [standalone planning library](../src/AgentFletch.Scheduling/Recurrence.cs)
is a non-packable .NET 10 project referenced only by tests. Run
`dotnet test --project tests/AgentFletch.UnitTests -- --filter-class AgentFletch.UnitTests.RecurrenceTests`
from the repository root. No scheduler or browser runs in this check.

```csharp
using AgentFletch.Scheduling;

var rule = Recurrence.Weekly(scheduleId, "America/New_York", new TimeOnly(8, 0),
    Enum.GetValues<DayOfWeek>(), GapPolicy.FirstValidMinute, RepeatPolicy.Earlier);
var preview = rule.Preview(now);
var candidate = rule.LatestMissed(activeCursor, now, TimeSpan.FromMinutes(60));
```

The example supplies policy choices explicitly. Use installed IANA IDs
from the system zone list (Linux with tzdata). Calendar lookup checks at
most 56 dates and shifts only within the intended date. Unsupported dates
or transitions can throw. Keep such revisions inactive. Use `Resolved.UtcDateTime`
for ordering, retain its offset and the original `Intended` label for display.
Persist the pair `(Key.ScheduleId, Key.Slot)` as a unique business key.
It does not replace the ledger's occurrence ID, claim or receipt. Never use
a preview as proof an operation was authorized or missed.

### [S02 · Durable schedule definitions and occurrence ledger](https://github.com/ricardodemauro/AgentFletch/issues/154)

Use provider-neutral contracts and EF Core SQLite revisions, planning cursor, history, outbox and ownership markers. Crash between provisioning steps leaves the root inactive. Verify restart, revision conflicts, duplicate requests, out-of-order coalescing, paused intervals, skipped history and stale generations with real SQLite.

The optional [SQLite adapter](../src/AgentFletch.Scheduling.Sqlite/SqliteScheduleLedger.cs)
implements the [ledger contract](../src/AgentFletch.Scheduling/Ledger.cs).
Only a trusted host may supply the authenticated owner, exact binding
fingerprint, operation ID and current instant. Do not store credentials.
Stop old writers and back up the entire private directory before upgrading.
The additive migration is forward-only. Never reopen a migrated database
with an old writer unaware of schedule ownership.

1. Provision allocates a fresh dedicated thread with its permanent ownership
   row in the same transaction. Publish the private catalog binding separately.
   Reopen pending roots by owner and schedule ID after interruption. Confirm
   only after verifying the exact published tuple. Confirmation leaves it paused.
   Ordinary prompt, queue and handoff starts cannot adopt that root.
2. BeginPlanning exercises planning state only. No host invokes it automatically.
   A trusted simulator can advance the persisted next slot by ID and generation.
   Recovery checks an explicit 0–1440 minute window. Offline selection is
   latest-only. Late live signals coalesce regardless of that window.
   Skipped ranges exclude the latest separately recorded due slot. Cutovers
   include the old revision through the edit, pause or archive instant. A paused interval generates no
   work. Resume from the new cursor. Revisions record the entire definition
   (including 1–1440 minute execution limit) and retain old forecasts in history.
3. Read history in ascending version pages. Replay an operation with its
   original expected version and intent to recover its immutable receipt.
   Timer generations in that same append-only log form the desired-state
   outbox. A null generation has no projection work. A generation without a
   next slot requests removal. Acknowledgment and projection belong to S05.
   The manual operation ID also identifies the request within that schedule.
   No S02 state authorizes execution or changes unattended grants.

### [S03 · Atomic host admission and run correlation](https://github.com/ricardodemauro/AgentFletch/issues/155)

Extend the existing runner and transaction boundary. Resolve an occurrence by key and intent before leasing. Prove one admission across two claimants, ambiguous commit, restart, revoked grants and a human race. Two dates share one thread with distinct runs. No synthetic User input, new Pi events or replay.

The internal [SQLite admission path](../src/AgentFletch.Scheduling.Sqlite/Admission.cs)
is exercised only with a scripted agent. No host or timer invokes it.
S03 combines the claim and admission in one write transaction. Schedule
version, thread revision, exact binding and eligible occurrence replace
a separately leased dispatch claim while no external queue exists. Check
the original occurrence and immutable intent first. An observed receipt
has no execution result and confers no permission to dispatch. On an
ambiguous commit the caller can observe or explicitly recover the existing
run. A missing proof propagates failure. Do not retry automatically.

The host supplies the trusted owner, binding fingerprint, clock, registry
and a fast local grant check. It must authenticate the caller even for
observation. This internal test seam does not sandbox arbitrary client,
tool or middleware implementations. No application host enables it.

The runner invokes run middleware with `IsHostInitiated` and projects a
labeled, unprivileged model input for this and retained earlier runs.
Only assistant output enters the conversation transcript. Read the durable
admission and join its RunId to the existing journal for current status.
Exercise the boundary using
`dotnet test --project tests/AgentFletch.IntegrationTests -- --filter-class AgentFletch.IntegrationTests.ScheduleLedgerTests`.

### [S04 · Authorization, deadlines and recovery](https://github.com/ricardodemauro/AgentFletch/issues/156)

Revalidate the approved registration and default-deny unattended grants before dispatch and effects. Apply configurable 20-minute default from admission with tighter operation limits. Fake-clock tests cover held operations, restart, expiry and no new effects. Keep unsupported roots disabled. Distinguish cancelling a run from pausing a schedule and preserve outstanding task IDs.

The internal scripted path binds approval to one wake, owner, profile
and exact registration. It requires a current host policy before admission,
every model dispatch and each tool effect. Only a separately approved
synthetic tool with its own native permission may run once, followed by
at most one continuation. Skills, workspaces, delegation, model and tool
middleware are excluded. Role or grant changes require fresh approval.

The receipt records both deadlines. During execution a monotonic clock
fences dispatch even with delayed cancellation. A run-scoped stop never
cancels other tasks. Pausing affects planning only. A separate forward-only
SQLite table records timeout requests while work is still running. A
pending signal cannot release a live lease. After restart an overdue
unsettled run without a confirmed signal needs explicit recovery. Unknown
tool effects take precedence over a terminal timeout and block later
admission. Neither reads nor recovery replay the run. Dedicated roots
cannot yet own child tasks. The descendant policy above is a future gate.

### [S05 · Quartz timer projection and reconciliation](https://github.com/ricardodemauro/AgentFletch/issues/157)

The [optional adapter](../src/AgentFletch.Scheduling.Quartz) is internal.
Only explicit local script mode or isolated tests start Quartz. One private
Linux host owns the complete trusted schedule catalog and directory (0700).
Create a new 0600 timers.sqlite with exclusive bootstrap and the embedded
create-only schema. Reopen with Validate after checking the exact schema
fingerprint and job type. Never apply the manual reset script. A rejected
store needs operator review. Back up both files with the host stopped.

On startup, reconcile each latest ledger generation in standby with the
revision's offline policy before permitting callbacks. An ID-only trigger
matches the occurrence, generation and revision. Re-read the owner's
current ledger version for CAS. Round submillisecond timer targets up,
leaving exact eligibility to the ledger. The read-back of the matching
one-shot and generation confirms projection. No outbox rows are deleted
or marked sent. Recheck after edits, on startup, and on host reconciliation
even if callbacks are lost. A failed projection needs another reconciliation.
No background poller, application wiring, grants or run dispatch are enabled.
Shutdown waits for the scheduler's jobs.

The [lock file](../src/AgentFletch.Scheduling.Quartz/packages.lock.json)
pins [Quartz 4.10.1](https://github.com/quartznet/quartznet/tree/v4.10.1)
and the existing SQLite provider. The repository-signed nupkg matched the
catalog SHA-512 in #157. Six approved Microsoft.Extensions packages resolve
through the existing 10.0.16 graph. Eight additional MIT packages at 10.0.0
and Quartz add 4,701,328 DLL bytes in a framework-dependent net10.0 adapter
publish. The package analyzer and runtime feature targets run at build time.
The analyzer was absent from publish. Preserve TimerNotices alongside the
consuming application's existing notices. The adapter stays out of the
five published library contracts and the current web host.

### [S06 · Schedules and History in the local app](https://github.com/ricardodemauro/AgentFletch/issues/158)

Owner-authorized Angular/API controls, next five, edit, pause/resume, manual run, cancellation, archive and filtered history. Exercise a published synthetic briefing via desktop and phone browser layouts, two tabs, session expiry, disconnect and restart. Verify factual run links, no child leakage, no duplicate effects and Pi parity. No live retrieval or publication.

Race three out-of-order busy wakes and verify every superseded link.
Preserve manual requests, queued input, claimed work and notices. During
deadline tests gate a model, tool and child separately. Assert a blocked
operation retains its lease through settlement and only the targeted
detached task receives cancellation. Keep previous receipts after archive.

### Local S06 planning and evidence boundary

[Local operator guide](../web/README.md#local-schedules-and-history).
The paired session resolves a private persistent owner. The local catalog
allows the existing Outline and Echo mock bindings. A save provisions a
dedicated root and confirms it as paused. No schedule is activated. The
server keeps existing saved choices, including zero catch-up, and returns
requested wall times, resolved local times and UTC instants.
The browser never supplies the actor, registration, tool set or thread root.
Read-only run links match owner, schedule, admission, occurrence and thread.
The web host ships the approved Quartz adapter. Default startup leaves it inactive.

Owner-wide run history supports exact agent, UTC admission date and cause
filters, with per-page outcomes. Schedule-specific history retains the
non-admission events. The fixed-clock rehearsal stays isolated. The ordinary Linux app can opt into
[local scripts](../web/README.md#opt-in-to-local-scripts-on-linux). It defaults to planning and cannot authorize live inference. The current history shows
ledger times and measured counters only. Exact settlement timestamps and
token totals unavailable in the journal are not estimated. Synthetic
timeout evidence is separate from the isolated pilot below.

### Scripted authority and restart

An explicit approval is an append-only ledger event separate from the
definition and owner session. Its operation ID identifies the grant.
Later receipts carry the current grant in the same transaction as each
state change. This preserves old journals without a schema change. The
`local-script-v2` profile permits up to three scheduled or manual runs of one pinned
scripted agent only, one local call per run, zero tools and the tighter
of the configured timeout and two minutes. Approval lasts 1–1440 minutes
and never starts planning. A new registration contract needs a new binding.

The ledger increments the reserved count with each admitted run in the lease transaction and
reads the latest committed permit again at dispatch. An already dispatched
operation still needs settlement. Pause keeps the permit but retires
unadmitted work. Edit, archive and explicit revocation remove it. A stale
revoke cannot affect a replacement grant. The single-owner host must check
the registration and expiry independently of login and keep the schedule
inactive when the registration is unavailable. On reopen retire abandoned
manual requests and out-of-window waiting slots before reconciling overdue
timers. The cursor stays intact. Never replay an uncertain admission.

## Isolated live acceptance

[PR #173](https://github.com/ricardodemauro/AgentFletch/pull/173) passed
[PR CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/53031619007)
and [main CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/53032647893)
with mock inference. A separately authorized one-shot run on the merged
tree then exercised Quartz, SQLite admission and AgentRunner through a
test-only client. The controller verified the admitted identity, reserved
one request and reconciled usage against the account debit before releasing
the verified synthetic answer. The grant was revoked and the schedule paused.
Receipt lookup after reopening the stores did not repeat the request.

See the [measured result and limits](v3-handoff.md#one-shot-pilot-result).
This run covered neither live browser scheduling nor recurring dispatch,
external tools, provider-enforced budgets or recovery after an ambiguous charge.
