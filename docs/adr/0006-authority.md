# 0006 · Discover public identities without granting authority

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — The effective agent can change between runs. Planning requests need eligible targets and a way to correct stale data.

**Decision** — Compose the current registered ID and display name into each system request. Resolve discovery from the authorized registry view. Bind draft CRUD to owner, caller, thread, current target and expiry. Check operation identity and version. Archive instead of deleting history. The scheduling recipe teaches discovery, timing and confirmation without conferring rights.

**Alternatives** — Copying the first owner's identity into history would leave stale roles after transfer. Returning registry configuration would expose private data. Treating selection as execution consent would bypass the owner.

**Consequences** — The host must refresh grants and keep incompatible caller scopes separate. Agents cannot activate a planning draft. The proxy transition changes model-facing invocation separately from the typed service.

**Evidence** — [Draft contract](../v3-handoff.md), [CRUD](https://github.com/ricardodemauro/AgentFletch/pull/179), [recipe](https://github.com/ricardodemauro/AgentFletch/pull/180), [identity](https://github.com/ricardodemauro/AgentFletch/pull/181).

## Owner discovery · [#257](https://github.com/ricardodemauro/AgentFletch/issues/257)

Keep `GET /api/agents` compatible. The paired owner's [read-only details projection](../../web/Host/AgentDetails.cs) starts from the same enabled choices. Resolve selectable routes and their common direct operations from host bindings, project skill IDs and workspace aliases from the startup snapshot, and review roles and deferred operations from the registered edge. Fixed workflows have concise descriptions of their host controls. Join availability from the existing model catalog. Displaying an operation does not authorize it. Thread creation, session revocation, disclosure, approval and dispatch checks remain authoritative.

Parsing a display label loses skill scope. A second editable catalog could diverge from actual permissions. Return only public fields, excluding retired bindings, paths, instructions and credentials. Keep read-only history separate. [Published host tests](../../web/tests/published.py) and [scripted profiles](../../web/tests/providers.py) exercise the boundary. Explicit grant expansion and an editor remain separate work.

### Immutable owner definitions · foundation only

Use one private store per owner. [AgentRevision](../../src/AgentFletch/AgentRevision.cs) keeps a stable machine ID across renames. An append-only [SQLite table](../../src/AgentFletch.Storage.Sqlite/AgentRevisions.cs) snapshots the public name, private instructions, immutable host profile reference and archive state. A new random binding per revision doubles as the optimistic edit token and the existing thread's private agent ID. Numeric versions alone could match a different edit on a restored branch. Do not serialize the snapshot to clients or logs.

An active definition is the latest unarchived revision. Archive is terminal. Old threads retain their binding for all historical runs. Start a fresh conversation after editing. Missing, retired and superseded bindings cannot admit new work. Existing profiles keep their bindings. The reserved `af-revision:v1:` namespace fails closed for unresolved legacy IDs. No backfill by label. Stop writers and restore the entire pre-upgrade directory for rollback.

Only the trusted host resolves an exact approved profile and current permission to the same model client. Check current revision at transactional admission and recheck both at model dispatch. Already dispatched work may still settle. No credentials, paths, clients or grants persist in the definition. This slice supports ordinary tool-free registration only. Existing scheduling, delegation, session and workspace bindings remain separate. No web editor or new Pi fields yet. Next, bind authenticated owner operations to exact revisions and approved profiles, then review wider capability decisions separately.

[SQLite and runner tests](../../tests/AgentFletch.IntegrationTests/AgentRevisionTests.cs) cover concurrent edits, divergent restore, rename, archive, identity, history and post-admission revocation.

### Local owner API and chat selection

[OwnerDefinitions](../../web/Host/OwnerDefinitions.cs) projects active SQLite revisions through AgentRegistry into the existing dispatcher bindings under the single-owner host lock. The default model is the fixed tool-free local Outline demo. Explicit session choices are described below. A revision change retires its dispatcher and ends its sockets. Historical markers keep the original display identity. Mutable labels cannot replace the binding. Existing Pi SessionStore wraps queue operations, so it forwards the store identity check to its exact backing instance. Removing that check would allow a registration from a different store.

The [owner API](../../web/README.md#custom-agents-in-local-chat) allows only the authenticated owner to read instructions on a specific definition. The picker and history receive public labels. [Pi tests](../../tests/AgentFletch.IntegrationTests/PiTests.cs) check the actual model request, [HTTP tests](../../web/tests/published.py) exercise the admission boundary and the [browser walkthrough](../../web/tests/demo.py) uses two tabs and a restart. The local demo ignores instruction semantics. The [owner editor](../../web/Client/src/agent-editor.ts) keeps unsaved changes in memory. A conflict requires explicit comparison and reload before a new save. Archive requires confirmation against the displayed binding. Other tabs receive a catalog invalidation only and fetch current eligibility from the host. No instructions travel over the broadcast channel.

Future tool, workspace and skill selection must start without access and use explicit server-authorized grants with read-only defaults. Loading a recipe cannot grant a tool. External models require separate transport authorization and disclosure.

### Read-only selection for ordinary saved revisions

Accepted for the library. Initially the web editor remained Outline-only. The previous registry explicitly refused all tools and skills on saved revisions. The startup workspace catalog authorizes specific named agents. Reusing their union of permissions would let a new definition inherit another agent's authority.

Store the requested [read scope](../../src/AgentFletch/AgentReadScope.cs) on an immutable revision. A nullable column upgrades existing stores to no selection. Migration is forward-only. To roll back, restore a consistent backup taken before upgrade. The versioned value contains only one logical alias, an exact subset of the three native readers and selected recipe IDs. A skill-only revision has no workspace. Archive keeps the historical selection. A plain definition save without a selection drops it. Neither saved selection nor historical receipts grant access.

Only the first-party [filesystem adapter](../../src/AgentFletch.Tools.FileSystem/RevisionReaders.cs) constructs these registrations. It has internal access to Core like the SQLite adapter so Core does not depend on filesystem code or accept arbitrary tools identified only by name. Use the existing Linux reader factory with one non-writable project root, existing web limits and independently approved host inputs. Resolve instruction-only recipes once via the existing skill loader. Reject a replacement registration and ignore alternate registry roots for the frozen snapshot. Skill disclosure starts fresh per run. No targets or deferred operations are granted.

The trusted host must supply a current authorization check for the exact owner, binding, client, workspace export and recipe versions. Admission and each model and tool dispatch check current permission and revision. Already dispatched work can settle. Revocation after the executing checkpoint retains the existing conservative interruption policy. Hosts must isolate stable trees and revoke before remapping an alias. A different export needs a new binding. [Integration tests](../../tests/AgentFletch.IntegrationTests/RevisionReaderTests.cs) use scripted clients, SQLite and native readers.

The initial library change refused these selections at the owner API pending an approved export menu. No implicit permission from named profiles or saved instructions.

### Session approval for custom readers

[Local reader setup](../../web/README.md#optional-local-reader-for-saved-agents) uses one dedicated operator export. A fresh menu generation at startup binds the operator alias, immutable directory generation and permitted packaged recipes. The local owner can select the native file reader and one recipe independently. No implicit grants from the catalog. A server-issued review binds the exact draft, selection, current revision, menu and paired session. An approval replaces the entire selection. Only the latest review is valid and only once. The ordinary save path cannot add access.

A persisted alias cannot prove that the same files are still authorized after restart. Instead of restoring grants, [OwnerDefinitions](../../web/Host/OwnerDefinitions.cs) binds the dispatcher only at approval to the session and revision lifetimes. Old reader chats use the history projection. Require a new approval on a fresh revision after restart or session expiry. The trusted operator must prevent replacement beneath a running export. Read results may remain in local history. The [scripted client](../../web/Host/OwnerExport.cs) follows only explicit owner commands and treats tool results as plain text. Existing Pi projection omits raw tool payloads. No provider, write, delegation or scheduling permission follows. [HTTP checks](../../web/tests/published.py) and [browser walkthrough](../../web/tests/owner_read.py) cover refusal, competing edits, native receipts and restart.

### Tool-free model selection for saved agents

Accepted for the paired local host. An immutable revision records the versioned destination for history. Reusing a persisted destination as a grant would silently route earlier chats to a new account. Instead the existing two-minute, single-use review binds the complete definition, prior revision, paired session and current Ollama generation. Session models and reader selections are mutually exclusive, with an explicit unscoped Outline revision between them. There is no additional catalog, client model override or provider fallback.

The existing session ledger binds new thread IDs. The resolver rechecks current revision and authorization on admission, queue and dispatch, and acquires a client per request. Replacement or retirement cancels the lease. Already transmitted data cannot be recalled. Startup restores labels and history only. No credentials enter the snapshot. See [operator instructions](../../web/README.md#tool-free-session-models-for-saved-agents), [session tests](../../web/tests/ollama_setup.py) and [browser walkthrough](../../web/tests/owner_model.py).

### One linked target for a saved revision · library prerequisite

Accepted for the library only. The existing registry refused every edge from a saved definition and linked delivery claims did not check a saved root revision. Enabling a general list of targets here could transfer authority between modes and across old chats. A second coordinator would split the task ledger.

[RevisionLink](../../src/AgentFletch/RevisionLink.cs) instead pins one public alias and a fresh host export generation in the immutable profile. Only the trusted factory can register that edge. It constructs a private two-agent registry and the existing linked runner. Separate cancellable owner and target grants are required. The owner callback must match the exact approved binding. Trusted host code supplies stable local scripted clients and packaged recipe. Core cannot attest to an arbitrary client’s transport. A profile string or a skill load alone cannot authorize work.

The sole deferred operation is a blocking linked assignment after a fresh delegation-v1 load. One child per episode, depth one, zero shared exchanges and a tool-free child. The explicit brief is data, stored locally with the result and task receipts. Current access is checked on input, queue, delivery and dispatch. SQLite checks the root revision inside root creation and run claim transactions, including child claims. Already dispatched work can settle. Revocation blocks new work and restart permits inspection through the store only. No automatic reattachment or replay.

[Scripted SQLite tests](../../tests/AgentFletch.IntegrationTests/RevisionLinkTests.cs) cover correlation, denied assignments, independent retirement and restart. The web approval decision follows.

### Session-bound local assignment in My agents

Accepted for [one optional Outline export](../../web/README.md#saved-agent-delegation). A general target picker would risk inheriting unrelated registrations or sharing history. The host instead binds the exact alias and startup generation with the existing two-minute single-use owner ticket and expected revision. A separate host lifetime retires the target at shutdown. The parent loses access on session or revision retirement. Neither recipe discovery nor reopening the catalog grants permission.

The fixed scripts send up to 400 characters of notes in a numbering brief, using the existing linked task panel and proxy. No queue or second assignment is offered. The historical view follows the parent ledger to the child and requires matching completed deliveries and messages before showing a returned result. Reopening never attaches a runner to retired work. This trades free-form delegation for a bounded, inspectable data flow. [Published checks](../../web/tests/owner_link.py) cover forged selections, competing edits, return correlation, removal and restart.

### One synthetic file and one model run · internal experiment only

The [single-read boundary](../../src/AgentFletch.Tools.FileSystem/SingleRead.cs)
is internal, with a scripted client and inventory in [SQLite integration tests](../../tests/AgentFletch.IntegrationTests/SingleReadTests.cs).
The ordinary web host cannot select it. The existing reader grants
a directory and the session provider rejects tool options. Joining those grants
would expose more than the owner reviewed.

A trusted host would prepare a distinct revision, an isolated stable Linux x64
export and an independently known synthetic digest. Only one printable ASCII
line with a final LF in README.md (up to 1024 bytes) is eligible. The host
must exclude concurrent writers, untrusted ancestors and mount changes.
The open descriptor prevents reuse of the approved inode. Check the named
file against the held mount and inode, require owner-only modes and a single
link, then hash the same bounded bytes used for the result. Integrity checks
may reread the file. Only one typed invocation may disclose it.

Approval consumes the exact in-memory review once, including on cancellation
or failure. The two-minute lifetime starts at preparation. A fresh thread
uses the ordinary runner, no queued inputs, a 90-second maximum and at most
two model calls. Continuation requires the matching successful read receipt.
A completed text turn alone proves no read. The client, model identity and
session are trusted host inputs. Tests simulate current inventory and approval,
not daemon verification or human consent. History can retain the plaintext
result. Never restore the pin, approval or pending work from history.

**Fixture-only transport.** The [published check](../../web/tests/ProviderFixture/SingleReadCheck.cs)
runs with `dotnet ProviderFixture.dll --single-read` and requires exclusive
use of 127.0.0.1:11434 by its synthetic Kestrel receiver before any requests.
It exercises pairing, XSRF, the selected session model and a simulated
[one-use confirmation](../../web/tests/ProviderFixture/ReadTicket.cs) of the
exact agent revision, system text, question, line, tag, digests, generation,
expiry and limits. The [adapter](../../web/tests/ProviderFixture/ReadTransport.cs)
checks the fixed inventory before dispatch, again after connection before
writing the body, and before accepting the result. Only the matched successful
read permits sending the line and receipt metadata. Lost replies do not
authorize retries. Inventory checks cannot rule out a daemon switching models
after a check. Revocation cannot recall bytes already sent.

**Browser fixture.** Only the [test executable](../../web/tests/ProviderFixture/ReadBrowser.cs)
registers the same-origin review endpoints. The paired owner first configures
the scripted loopback session. Opening the offer shows the agent revision,
alias and filename without opening the file. Explicit local approval consumes
that offer and pins the file for preview. It cannot dispatch. Sharing requires
the checkbox and a separate action before the original expiry on the
[review screen](../../web/Client/src/read-sample.ts). The server compares the
entire reviewed value, including a nonce, to its single pending selection.
Session or model retirement, expiry and cancellation stop the pending or
active work. The pin stays held through settlement. A read-only conversation
marker precedes the first dispatch so a crash cannot silently requeue the
input. No dispatcher or reusable grant is attached on restart.

Run `python3 web/tests/read_sample.py WEB_PUBLISH FIXTURE_PUBLISH` on Linux x64
with the existing web test prerequisites. Add `--chromium` for the desktop
and phone journeys using existing Chromium, Playwright and certutil with
temporary browser trust. The [test](../../web/tests/read_sample.py) prepares
disposable data. It never needs a model, account or key. Port 11434 must be free.

**Still gated.** An actual daemon would receive the displayed system text
(including agent identity), question, model tag and read schema, then the
call and read result. It could forward data. Real use requires independent
evidence of cloud-disabled operation and blocked external egress. No ordinary
combined profile, installed daemon compatibility or human acceptance is claimed.
