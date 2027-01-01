# 0003 · Separate wire compatibility from application controls

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Local C# and non-C# consumers need compatible streaming and steering. Administrative controls also require owner authority.

**Decision** — Stdio and WebSocket share the supported Pi subset. The local .NET host serves Angular, authenticated application endpoints and the conversation socket. Pair locally, verify session and origin, and enforce authorization again at admission. Use application endpoints for task panels, schedule controls and approval.

**Alternatives** — A JSON-RPC replacement or custom Pi event types would break existing clients. Treating a thread ID as a bearer capability would let a stale address override revocation.

**Consequences** — Preserve Pi parity and test HTTP and socket admission separately. A disconnect or logout does not prove cancellation. Keep permanent hosting deferred. A temporary preview does not establish a supported deployment.

**Evidence** — [Pi subset](../pi-protocol.md), [web host](../../web/README.md), [admission race fix](https://github.com/ricardodemauro/AgentFletch/pull/151), [V2 handoff](../v2-handoff.md).

**Session credentials · [#256](https://github.com/ricardodemauro/AgentFletch/issues/256)** — The [Linux opt-in launch](../../web/Demo/START-HERE.md#optional-ollama-cloud-session) binds one fixed Ollama Cloud text route to a paired owner. The settings endpoint checks origin, XSRF, session, revision and consent. A replacement atomically retires the prior set of thread IDs. Check membership again on the outbound transport after slot acquisition. Signal cancellation to the old sockets and calls. Already sent requests can still incur charges. No automatic resume under another credential.

Store the key only in private server process memory. No approved Linux keyring integration exists here. A plaintext file or a disk encryption key stored beside the data would not provide the intended backup boundary. This requires fresh setup after sign-out or restart and leaves older cloud chats read-only. Environment-backed developer routes retain separate identities. Exercise [settings admission and browser recovery](../../web/tests/ollama_setup.py) with synthetic keys only.

**Ollama loopback · #256** — Reuse session revocation with a separate [launcher, workspace and binding](../../web/Demo/START-HERE.md#optional-ollama-loopback-session). A fixed numeric loopback socket, no proxy, credentials or redirect, and an exact installed tag avoid arbitrary endpoints and downloads. Reject remote aliases, ambiguous identity and unsupported metadata from [the tags API](https://github.com/ollama/ollama/blob/main/docs/openapi.yaml). Pin the advertised digest on owner confirmation and compare again after slot acquisition. The existing transport fence still checks session authority before chat dispatch. The daemon resolves a tag separately from inventory, so this cannot attest inference location or cloud settings. Strict local-only support remains unverified. [Synthetic acceptance](../../web/tests/loopback.py) requires exclusive ownership of port 11434 and fails if occupied.

## OpenRouter first-run decision

**Deferred under [#256](https://github.com/ricardodemauro/AgentFletch/issues/256).** Keep OpenRouter disabled in all demo launch modes. The separate [developer adapter](../../web/Host/ProviderClient.cs) requests `openai/gpt-oss-120b` only on `coreweave/fp4`, requires supported parameters, disallows fallback and explicitly disables four plugins. It checks streamed model and provider identity. [Scripted browser coverage](../../web/tests/providers.py) exercises successful routing and refusals. The adapter does not set `provider.zdr` or `provider.data_collection`. No response check can prevent a disclosure that already happened.

**Evidence and alternatives, 2027-01-01**

- The [public endpoint list](https://openrouter.ai/api/v1/endpoints/zdr) showed that exact model and tag with `safety_retention: false`. This is a changing public catalog. [Provider defaults](https://openrouter.ai/docs/guides/privacy/provider-logging) can differ from individual endpoint policies.
- [Request-level ZDR](https://openrouter.ai/docs/guides/features/zdr#allowing-or-excluding-safety-retention) inherits account and guardrail rules. Self-serve accounts allow Safety Retention by default. The [published API schema](https://openrouter.ai/openapi.json) exposes training flags and per-author ZDR requirements in [key information](https://openrouter.ai/docs/api/api-reference/api-keys/get-current-api-key), but omits the effective Safety Retention choice. Guardrail configuration has separate OpenAI and other-model controls with inheritance. A single guardrail record cannot establish the full effective policy. Do not request management credentials.
- [Data collection](https://openrouter.ai/docs/guides/privacy/data-collection) includes request metadata. Optional logging and legal preservation exceptions matter even with ZDR. Neither the public list nor a successful test attests absence of collection.

**Reconsider only with** supported, current evidence binding the actual key and effective account, guardrails, logging and training settings to the exact endpoint, excluding Safety Retention and any alternate upstream. Require explicit owner consent and a separately versioned route with [collection denied](https://openrouter.ai/docs/guides/routing/provider-selection), ZDR enforced, no fallback or external plugins. Refuse before sending on absent, stale or conflicting evidence. Test drift and refusal with synthetic inputs. No provider policy can be inferred from AgentFletch's own no-collection commitment.
