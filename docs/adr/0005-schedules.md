# 0005 · Separate schedule intent, timing and execution

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Recurrence must survive restarts without turning duplicate callbacks into duplicate effects.

**Decision** — EF owns definitions, immutable revisions, the occurrence ledger and history. Quartz persists a separate timing projection with ID-only work. Each schedule has one persistent thread and registered target. Admission correlates each occurrence to a distinct run. Keep only the latest unclaimed busy slot. Offline catch-up defaults to the latest within 60 minutes. By default, resolve a clock gap to the first valid minute and a fold once at the earlier instant. An owner may instead skip a gap or choose the later instant. A 20-minute default deadline starts at admission, subject to tighter agent limits.

**Alternatives** — Keeping business history in Quartz would couple operator evidence to a replaceable timer. Queueing all missed slots would cause bursts and process stale instructions.

**Consequences** — A reconciliation step is necessary. Pause prevents new admissions. A deadline signal cannot release an unsettled lease. A separate finite revocable grant survives browser logout. The ordinary app defaults to planning, with explicit local scripted execution only. The one-shot model pilot did not enable recurring paid work.

**Evidence** — [Design](../v3-scheduling.md), [walkthrough and pilot](../v3-handoff.md), [local controls](https://github.com/ricardodemauro/AgentFletch/pull/178).
