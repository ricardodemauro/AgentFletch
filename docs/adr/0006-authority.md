# 0006 · Discover public identities without granting authority

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — The effective agent can change between runs. Planning requests need eligible targets and a way to correct stale data.

**Decision** — Compose the current registered ID and display name into each system request. Resolve discovery from the authorized registry view. Bind draft CRUD to owner, caller, thread, current target and expiry. Check operation identity and version. Archive instead of deleting history. The scheduling recipe teaches discovery, timing and confirmation without conferring rights.

**Alternatives** — Copying the first owner's identity into history would leave stale roles after transfer. Returning registry configuration would expose private data. Treating selection as execution consent would bypass the owner.

**Consequences** — The host must refresh grants and keep incompatible caller scopes separate. Agents cannot activate a planning draft. The proxy transition changes model-facing invocation separately from the typed service.

**Evidence** — [Draft contract](../v3-handoff.md), [CRUD](https://github.com/ricardodemauro/AgentFletch/pull/179), [recipe](https://github.com/ricardodemauro/AgentFletch/pull/180), [identity](https://github.com/ricardodemauro/AgentFletch/pull/181).
