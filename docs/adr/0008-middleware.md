# 0008 · Extend native middleware without editing the journal

Recorded 2027-01-01 · Shipped locally · Supersedes none · Superseded by none

**Context** — Large results can crowd out evidence. Different models handle corrections and context differently.

**Decision** — Reuse the typed runner boundaries and one continuation. Apply limits, older-result clearing, optional summaries and final budgets to the model projection. Keep the authoritative transcript, scoped receipts and active instructions. Detect loops, sanitize errors and support explicit approvals. Limit telemetry to metadata and protect sensitive boundaries.

**Alternatives** — Editing stored results would corrupt recovery evidence. Blanket retries cannot distinguish temporary reads from an unknown effect. Importing another agent runtime would duplicate execution ownership.

**Consequences** — Projection must preserve call/result pairs and critical evidence. The optional summary selector extracts existing lines of older ordinary assistant replies. It preserves user text and must keep qualifications with claims. The approval callback must verify the current owner and revision before and after checkpointing. Streaming inspection buffers a bounded response and protects only the core boundary. Context budgets are estimates. Deterministic comparisons can establish mechanics only. ModelNext already permits client selection and a limited retry before the first update. Expanded routing and retry policies, rubric evaluation and emulation remain separate proposals.

**Implementation sequence**

| Stage | Scope | Review |
| --- | --- | --- |
| M1 | Limit text and authorize original retrieval | [#203](https://github.com/ricardodemauro/AgentFletch/pull/203) |
| M2–M4 | Clear replaceable pairs, extract older replies and check the final context | [#204](https://github.com/ricardodemauro/AgentFletch/pull/204) |
| M5–M7 | Stop unchanged calls, distinguish refusal from uncertainty and enforce owner approval | [#205](https://github.com/ricardodemauro/AgentFletch/pull/205) |
| M8–M10 | Inspect sensitive boundaries, observe settlement and compare scripted scenarios | [#206](https://github.com/ricardodemauro/AgentFletch/pull/206) |

**Evidence** — [Middleware roadmap and individual M1–M10 issues](../fixed-tool-catalog.md#middleware-follow-up), [host configuration](../model-middleware.md), [package comparison](../../tests/PackageConsumer/MiddlewareMatrix.cs), [existing callbacks](../../src/AgentFletch/AgentMiddleware.cs).

**Operational logging · [#248](https://github.com/ricardodemauro/AgentFletch/issues/248)** — Keep M9 as the only core observation boundary. Attach hashed identifiers and measured dispatch to settled invocation receipts. Join worker deliveries at admission and schedule receipts in the host. A dedicated opt-in JSON console provider isolates the [operator fields](../operational-logs.md) from framework scopes, transport bodies and arbitrary exception text. Logging every message or wrapping tools again would expose data and risk changing dispatch. Settlement-only delivery sacrifices in-flight visibility and may lose observations on crash. No log authorizes recovery.

**Local diagnostics · [#254](https://github.com/ricardodemauro/AgentFletch/issues/254)** — Emit optional [BCL metrics and retrospective spans](../telemetry.md) from M9 after settlement. Keep the official OpenTelemetry SDK in the consuming web host. Independent logging and diagnostics switches share one observation. Opening spans around live calls would risk ambient context propagation and inaccurately imply a continuous parent across restarts. This choice sacrifices live progress and automatic distributed tracing. Use existing private receipt IDs for local joins, never as metric dimensions.
