# 0003 · Separate wire compatibility from application controls

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Local C# and non-C# consumers need compatible streaming and steering. Administrative controls also require owner authority.

**Decision** — Stdio and WebSocket share the supported Pi subset. The local .NET host serves Angular, authenticated application endpoints and the conversation socket. Pair locally, verify session and origin, and enforce authorization again at admission. Use application endpoints for task panels, schedule controls and approval.

**Alternatives** — A JSON-RPC replacement or custom Pi event types would break existing clients. Treating a thread ID as a bearer capability would let a stale address override revocation.

**Consequences** — Preserve Pi parity and test HTTP and socket admission separately. A disconnect or logout does not prove cancellation. Keep permanent hosting deferred. A temporary preview does not establish a supported deployment.

**Evidence** — [Pi subset](../pi-protocol.md), [web host](../../web/README.md), [admission race fix](https://github.com/ricardodemauro/AgentFletch/pull/151), [V2 handoff](../v2-handoff.md).

**Session credentials · [#256](https://github.com/ricardodemauro/AgentFletch/issues/256)** — The [Linux opt-in launch](../../web/Demo/START-HERE.md#optional-ollama-cloud-session) binds one fixed Ollama Cloud text route to a paired owner. The settings endpoint checks origin, XSRF, session, revision and consent. A replacement atomically retires the prior set of thread IDs. Check membership again on the outbound transport after slot acquisition. Signal cancellation to the old sockets and calls. Already sent requests can still incur charges. No automatic resume under another credential.

Store the key only in private server process memory. No approved Linux keyring integration exists here. A plaintext file or a disk encryption key stored beside the data would not provide the intended backup boundary. This requires fresh setup after sign-out or restart and leaves older cloud chats read-only. Environment-backed developer routes retain separate identities. Exercise [settings admission and browser recovery](../../web/tests/ollama_setup.py) with synthetic keys only.
