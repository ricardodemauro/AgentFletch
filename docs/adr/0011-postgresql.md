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
   generates PostgreSQL DDL for conversations only. It exercises quoted predicates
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
delivery. Remote failover and PostgreSQL
runner integration remain separate gates.

The [commit loss probe](../../tests/AgentFletch.PostgreSqlTests/CommitLoss.cs)
uses the SQLite store's shared checkpoint transition, stamp generation, proof
and acknowledgement policy. An isolated one-connection Unix socket relay cuts
the next request before forwarding COMMIT or discards the first response
after forwarding it. A new direct session proves rollback or commit behind
the writer barrier. A proven Executing marker without the original
acknowledgement must still refuse dispatch. No payloads are recorded by the
relay. This exercises a disposable local database, not a production driver
selection or remote failover.

The [process fixture](../../tests/AgentFletch.PostgreSqlTests/ProcessLease.cs)
restarts the disposable cluster during a live owner process. Another process
observes the dirty epoch. It can neither start normally nor take the shared local run file. The
old session fails ownership checks even with its original nonce. After the
owner exits, a [recovery-only store](../../tests/AgentFletch.PostgreSqlTests/RecoveryStore.cs)
attaches the existing single root to AgentRunner. The runner generates the
interrupted pair, pause and uncertain hold. Both providers use the same EF
terminal transition, transcript codec, owner and root updates and operation
digest. A cancelled or stale observation cannot recover. Repeating the same
operation returns its outcome without a second write. Reopen verifies the
single stamp, paired result, closed claim and persistent hold.

The disposable [host fence](../../tests/AgentFletch.PostgreSqlTests/HostFence.cs)
serializes the loss monitor and recovery write on the same dedicated,
unpooled advisory-lock session. Startup under the writer barrier requires
the exact observed epoch on a dirty store. Recovery starts only after taking
the local run file. A failed lease check cancels parked work and refuses
further writes. Reopen checks the replacement epoch. This is a fixture for
one interrupted root, without a clean shutdown path. Keep selection disabled
until all admissions, dispatch and writes share this boundary. A root-only recovery adapter rejects
normal chat, queue and child operations. Extending the isolated adapter into
another runtime would duplicate policy. Instead move the remaining shared
ledger projections and transitions behind the existing EF context, provision
the child, question, answer and delivery tables separately, then test their
wake and cancellation races through the runner before scheduling parity.
