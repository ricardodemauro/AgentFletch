# 0011 · Optional PostgreSQL storage

Recorded 2027-01-02 · Accepted, test-only conversation bootstrap · Supersedes none · Superseded by none

**Context** — The owner selected PostgreSQL as a second EF Core provider.
[Canonical evidence](0002-storage.md) must survive process loss and competing
claims. SQLite serializes writers, checks actual DDL and uses local file leases.
Changing a connection string would lose those assumptions.

**Decision** — Keep SQLite as the default and preserve its existing migrations,
CLR names and public APIs. Share internal rows and relational mappings by source
where both providers apply the same rules. Keep SQL dialects, migrations, history,
DDL validation and connection configuration provider-specific. Keep EF outside
the runner, workers and Pi. No provider selector ships in this increment.

Support one selected store per installation on one trusted host. Keep local
owner and per-run file leases. Bind a database identity to a private directory.
A copy can retain that identity. Require exclusive operator control during
restore. Fence each writer with the current host epoch, a dedicated unpooled
advisory lock for the host lifetime and a persistent dirty marker. On lock loss
stop admission and dispatch. Require explicit recovery after verifying the old
process is gone and effects have settled or are quarantined.

Use a repeatable snapshot for multi-query reads. Initially serialize mutations
with one transaction-scoped row lock before checking current state under READ
COMMITTED. For ambiguous commits acquire the same barrier and **then** query
the operation stamp, digest and run in a fresh statement. A missing stamp in
an earlier snapshot cannot release a claim. Preserve nonce and revision checks.
Do not retry unknown effects or hold transactions over external work.

**Alternatives** — Separate implementations of the whole runtime can drift on
authorization and recovery. Dual writes and automatic imports would introduce
new partial-commit states. Defer MySQL and multi-host operation.

**Consequences and acceptance gates**

1. Isolate the approved Npgsql 10.0.4 driver and EF provider. Lock and audit the
   graph. Compare the existing SQLite snapshot, migration fixtures, lease and
   admission tests, package consumers and Pi replay. The
   [probe](../../tests/AgentFletch.PostgreSqlTests/ConversationSchemaTests.cs)
   generates PostgreSQL DDL for the covered tables. It exercises quoted predicates
   and UTC ticks. The default probe opens no connection. CI also exercises an isolated server.
   Neither enables a PostgreSQL store.
2. Before activation, test explicit offline provisioning with a separate DDL
   role, verified TLS, private credentials, least privilege and exact schema
   validation. Reject unsupported versions, wrong identities, conflicting
   configuration and unported host paths before serving. Never fall back.
   Verify timestamp ties, offset requirements, UUID ordering, owner-bound
   pagination, exact receipt bytes and Unicode limits on both engines.
3. Race processes on claim, question, answer and delivery. Inject failure before
   and after commit, at external dispatch and during lock loss. Prove one
   terminal receipt or a hold with no replay, including a writer paused before commit.
4. Prove atomic run, schedule and receipt admission. Race expired and replaced
   grants, account holds, duplicate triggers and latest-only catch-up. Verify
   same thread, distinct runs and unresolved timeout holds on restart. Keep
   [Quartz](0005-schedules.md) on a private SQLite projection and reconcile
   from canonical state. [Reservations](0010-provider-recurrence.md) stay offline.
5. Verify stopped matched database and directory backups, interrupted upgrades,
   isolated restore, HTTPS pairing, WSS chat, cancellation and owner isolation.
   Roll back to a matched prior set only before new work. Otherwise reconcile
   newer effects first. A future named Compose profile must leave the database
   port private and ordinary SQLite startup unchanged.

**Evidence** — Run `dotnet restore tests/AgentFletch.PostgreSqlTests --locked-mode -p:NuGetAuditMode=all`
and `dotnet test --project tests/AgentFletch.PostgreSqlTests --no-restore`.
The optional project stays outside the default solution and web publish.
The [notices](../../tests/AgentFletch.PostgreSqlTests/Npgsql-notices.txt)
identify the upstream source for each approved package.


For server validation run `bash tests/AgentFletch.PostgreSqlTests/server.sh`
after the build, only on a disposable Linux runner with PostgreSQL 18 or 16
already installed under /usr/lib/postgresql. The harness provisions its own
temporary cluster with peer authentication, an isolated loopback TLS test and no system
service changes. It tests the generated schema, tick round trip, stale save,
duplicate running-thread refusal and persistence across a server restart.
It stops the cluster and leaves the private files to the disposable runner.
The fixture has a [frozen EF migration](../../tests/AgentFletch.PostgreSqlTests/Migrations/Conversations.cs)
and a dedicated history table. Only an explicit provision operation may create
the schema in the fresh fixture database. The restricted application role
checks cluster identity, privileges and the catalog against an external stamp
before use. The stamp includes object IDs and is valid only on the same cluster
across a stopped restart. Logical restore or an engine upgrade requires a
separate verified rebaseline. The operating system account controls both test
roles. Role isolation here tests database privileges, not hostile local users.

Provisioning remains private peer-socket only. For application-role tests the
harness also binds only 127.0.0.1, requires client certificate authentication
and uses Npgsql VerifyFull with an ephemeral test CA. It checks a wrong
server identity, wrong CA, wrong client identity and wrong cluster ID. No
trust store changes or caller-selected hosts. The server must present the
right IP address in its certificate. This does not validate a remote deployment,
production credentials, other ledger tables, leases or provider selection.

The [shared storage vectors](../../tests/AgentFletch.IntegrationTests/ConversationValues.cs)
exercise migrated SQLite and the disposable PostgreSQL cluster on reopen.
They cover two thread IDs ordered across the UUID sign bit, a thread-scoped
ordinal cursor with timestamp ties, the last UTC tick before midnight, nullable
receipt times, embedded NULs, combining and supplementary characters and
opaque JSON including duplicate keys. These are storage round trips only.
The PostgreSQL mapping rejects non-UTC offsets and malformed UTF-8 or UTF-16
payloads. Provider activation remains a separate gate.

The optional second migration covers only the four tables used by the
[schedule run index](../../src/AgentFletch.Scheduling.Sqlite/RunIndex.cs).
[Shared vectors](../../tests/AgentFletch.IntegrationTests/OwnerPages.cs)
compare the SQLite ledger API with a read-only PostgreSQL query after restart.
They check competing readers, equal timestamps across schedules, version ties,
foreign and unknown cursors, archival and refusal of a stale update. The
PostgreSQL fixture grants column reads for this query only. Ownership is a
query invariant, not a database row security policy. Other filters, actual
admission, upgrades of populated stores and crash recovery remain unproved.

The [checkpoint race](../../tests/AgentFletch.IntegrationTests/CheckpointRace.cs)
is a storage experiment with separate connections. SQLite uses the store's
actual proof API. The PostgreSQL fixture requires a singleton writer row under
READ COMMITTED and verifies the observer is waiting on the writer before
commit or rollback. A separate statement reads the exact operation after the
barrier. A stale owner cannot update the run. Competing claims permit one
in-memory counter increment, then a simulated lost result leaves a persistent
uncertain invocation and hold. This does not provide exactly-once external
delivery. Process lease loss, transport failure during commit and PostgreSQL
runner integration remain separate gates.

### Operational acceptance matrix

SQLite remains the only selectable store. The disposable server exercises real
SQL with synthetic data. The closed [commit experiment](https://github.com/ricardodemauro/AgentFletch/pull/316)
and [single-root recovery experiment](https://github.com/ricardodemauro/AgentFletch/pull/318)
are design evidence only. Neither is part of this implementation. A test
adapter for one interrupted root cannot establish that *all* writes and
dispatches are fenced.

| Boundary | Current evidence | Required before selection |
| --- | --- | --- |
| Bootstrap | Fresh isolated cluster, separate roles, schema stamp and loopback mTLS | Reject wrong provider, identity, configuration and populated schema drift before startup. Test explicit stopped upgrade and rollback from backup. |
| Saved agents | [Shared EF predicates and inserts](../../src/AgentFletch.Storage.Sqlite/RevisionLedger.cs), append-only application privileges and [competing connections](../../tests/AgentFletch.PostgreSqlTests/RevisionRace.cs) | Also fence run start, enqueue, task creation and task admission under the same writer lock. Loading a selection never restores authority. |
| Conversation and queue | Value vectors and isolated stale row update | Compare public store transcripts, checkpoints, queue preconditions, clear and claim across competing processes. Require the same winning revision and no partial claims. |
| Host and recovery | Writer barrier and simulated uncertain result | Lose the dedicated connection during work, stop stale dispatch and completion, require process exit and explicit epoch takeover. Interrupt COMMIT, reconcile the exact stamp via an independent connection after the barrier. Recover once, preserve uncertain holds across restart and count effects without retry. |
| Tasks | Shared task projection on synthetic linked and detached histories | Exercise real runner and workers with linked and detached children. Race nonce replacement, cancellation, clarification and completion. Reopen with one correlated answer and delivery or an explicit hold. |
| Schedules | Read-only owner pages | Compare occurrence CAS, grant expiry, reservations, missed slots, cancellation and Quartz projection rebuild after restart. Reject duplicate admission. |
| Operator path | Separate development database volume | Verify private backup and isolated restore of database plus matching local state. Pair and chat over HTTPS/WSS on native and Compose hosts, prove selected provider, history and no replay. Never fall back to another database. |

The fourth frozen migration adds immutable agent snapshots. Thread creation
checks the current opaque binding and inserts in one transaction. PostgreSQL
takes the writer row **before** reading the binding in a separate statement.
The server test holds an archive open, demonstrates a blocked admission and
rolls it back. A committed replacement defeats a competing edit, and a
committed archive defeats a waiting admission. After a server restart a fresh
test process checks the two admitted historical threads, removed selection
and terminal archive. This tests concurrent connections and stopped restart,
not loss of a running owner.

### Interactive admission boundary

[InteractiveLedger](../../src/AgentFletch.Storage.Sqlite/InteractiveLedger.cs)
shares the store's EF checks, run, first message and queue transitions. The
SQLite caller still owns its transaction, continuation validation, task
checkpoint, file lease and commit policy. PostgreSQL currently calls these
operations **only in tests**, inside the provisioned writer barrier. It
does not own a production lease or dispatch a model.

[Two test processes](../../tests/AgentFletch.PostgreSqlTests/InteractiveRace.cs)
observe the same idle thread. The lock holder waits for database evidence of
a blocked writer, then commits a run, user message and queued input together.
The loser must reject the stale start, append and clear. After an exact clear
and new append, server restart must preserve one run, one message and the
next monotonic input position. Rolling back a steering claim leaves the input
pending. A retired revision and a schedule root must refuse ordinary admission.

This leaves real dispatch fencing, committed steering with its checkpoint,
task-root queue stamps, arbitrary command identifier encoding (including NUL),
process loss and commit acknowledgement loss open. An active run in this
fixture is a row to inspect on restart, never a signal to retry work.

### Owner loss and inspection gate

The [private server scenario](../../tests/AgentFletch.PostgreSqlTests/OwnerScenario.cs)
uses one installation file and one reserved run per test. The fifth migration
adds an append-only journal. It binds the local installation ID to a sequence,
fresh owner nonce and separate run ID. An empty journal permits first acquisition.
A dirty journal permits only explicit inspection of the exact interrupted entry.
The [session](../../tests/AgentFletch.PostgreSqlTests/OwnerSession.cs) holds
the file exclusively and takes one advisory lock on its unpooled connection.
Every governed write checks the exact granted lock and latest entry after
the writer barrier and before commit. Failure cancels the owner permanently.
Disposal releases handles without granting a successor dispatch authority.

Two independent processes check both locks. The server restarts after an
acknowledged synthetic execution and before commit of a queued input. While
the former process still holds the file, the database lock becomes available
but local takeover must fail. After process exit, inspection marks the single
executing invocation uncertain and appends a non-executing entry atomically.
A later restart checks that the queue change rolled back and the effect count
is still one. The fixture uses shared interactive admission, a synthetic call
and a counted local effect. It does not finish a runner transcript, monitor
idle connections, or test a dropped COMMIT acknowledgement. The caller
must check ownership before dispatch. An external effect cannot be fenced
atomically by a database lock.

Keep the production selector disabled. Before restore acceptance, stop and
back up a matched store and directory with a pending occurrence. Resume the
source for one synthetic effect. Restore the earlier pair into an isolated
inspection instance and cross the due slot with readable history, zero claims
and zero model or tool calls. Require exclusive operator reconciliation of
effects since the backup and a separate explicit activation. Neither a copied
installation ID nor an advisory lock coordinates independent databases.

### Process loss inside COMMIT

The Linux [queue test](../../tests/AgentFletch.PostgreSqlTests/QueueOutcome.cs)
uses the same EF append as SQLite. A disposable deferred foreign key outside
the application schema lets the [coordinator](../../tests/AgentFletch.PostgreSqlTests/commit-window.py)
block an actual COMMIT. It confirms the writer backend, blocker and active
statement, stops only its own client process, then checks the blockage again.
Changing the referenced key forces rejection. Rolling back a different key
change permits commit of a distinct command. A fresh process acquires the
writer barrier and checks the exact run, queue and initial message before
the stopped client exits. Reopen checks the one surviving pending input.
Neither command is retried.

This establishes outcomes when a process cannot consume the reply. It says
nothing about whether bytes reached a socket. It does not implement general
queue idempotency, operation-stamp recovery for task checkpoints, or an
operational provider. No external action runs in either case.

### Task history projection

The sixth fixture migration adds tasks, frozen pairs, questions, answers,
deliveries and receipts. Both providers now use the same EF relationships,
[thread snapshot and task validation](../../src/AgentFletch.Storage.Sqlite/LedgerView.cs).
SQLite retains its deferred read transaction and original migration history.
PostgreSQL uses repeatable reads, native booleans, null-safe outcome checks
and quoted partial indexes. The application role may only read the new tables.

The private server check first runs scripted linked clarification and detached
worker completion through AgentRunner on **fresh SQLite**. The test generator
cannot select an existing database or a provider. A bounded synthetic fixture
contains both public task views and the supporting rows. Only the provisioning
role seeds them in the disposable database. Compare each reconstructed public
view, including its ordered receipt identities, before and after restart. Reject
inconsistent outcomes, a pending delivery with a consumed receipt and attempts
to modify authorization through the read role.

This is a projection test, not a database transfer feature. PostgreSQL does
not yet execute either workflow. Next prove concurrent task changes, nonce
replacement, receipt consumption, worker wake and cancellation through the
actual store transaction and recovery boundaries before scheduling parity.
