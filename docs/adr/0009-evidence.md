# 0009 · Separate deterministic acceptance from live evidence

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Tool and UI behavior must remain reproducible without credentials. Provider capabilities and external network policy vary.

**Decision** — Verify the real entry point with isolated stores, scripted clients, package consumers and published browser checks. Require independent review and exact CI. Live trials need a separately authorized bounded case with accountable attempts and actual usage. Preserve a refusal as evidence of refusal.

**Alternatives** — Repeating paid calls in CI exposes cost and nondeterminism. Mock success cannot establish actual provider behavior, billing, external DNS control or browser device support.

**Consequences** — Keep partial results explicit. Do not use a proxy address, a challenge response, a successful tool invocation or a local price estimate as proof of safe retrieval, a verified fact or a hard billing cap.

**Evidence** — [Verification guide](../../.agents/skills/agentfletch-verify/SKILL.md), [local acceptance](../v2-handoff.md), [retrieval gate](https://github.com/ricardodemauro/AgentFletch/issues/84), [scheduling pilot](../v3-handoff.md).
