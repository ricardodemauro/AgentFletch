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

[OwnerDefinitions](../../web/Host/OwnerDefinitions.cs) projects active SQLite revisions through AgentRegistry into the existing dispatcher bindings under the single-owner host lock. Only the fixed tool-free local Outline model is eligible. A revision change retires its dispatcher and ends its sockets. Historical markers keep the original display identity. Mutable labels cannot replace the binding. Existing Pi SessionStore wraps queue operations, so it forwards the store identity check to its exact backing instance. Removing that check would allow a registration from a different store.

The [owner API](../../web/README.md#custom-agents-in-local-chat) allows only the authenticated owner to read instructions on a specific definition. The picker and history receive public labels. [Pi tests](../../tests/AgentFletch.IntegrationTests/PiTests.cs) check the actual model request, [HTTP tests](../../web/tests/published.py) exercise the admission boundary and the [browser walkthrough](../../web/tests/demo.py) uses two tabs and a restart. The local demo ignores instruction semantics. The [owner editor](../../web/Client/src/agent-editor.ts) keeps unsaved changes in memory. A conflict requires explicit comparison and reload before a new save. Archive requires confirmation against the displayed binding. Other tabs receive a catalog invalidation only and fetch current eligibility from the host. No instructions travel over the broadcast channel.

Future tool, workspace and skill selection must start without access and use explicit server-authorized grants with read-only defaults. Loading a recipe cannot grant a tool. External models require separate transport authorization and disclosure.
