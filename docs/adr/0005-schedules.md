# 0005 · Separate schedule intent, timing and execution

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Recurrence must survive restarts without turning duplicate callbacks into duplicate effects.

**Decision** — EF owns definitions, immutable revisions, the occurrence ledger and history. Quartz persists a separate timing projection with ID-only work. Each schedule has one persistent thread and registered target. Admission correlates each occurrence to a distinct run. Keep only the latest unclaimed busy slot. Offline catch-up defaults to the latest within 60 minutes. By default, resolve a clock gap to the first valid minute and a fold once at the earlier instant. An owner may instead skip a gap or choose the later instant. A 20-minute default deadline starts at admission, subject to tighter agent limits.

**Alternatives** — Keeping business history in Quartz would couple operator evidence to a replaceable timer. Queueing all missed slots would cause bursts and process stale instructions.

**Consequences** — A reconciliation step is necessary. Pause prevents new admissions. A deadline signal cannot release an unsettled lease. A separate finite revocable grant survives browser logout. The ordinary app defaults to planning, with explicit local scripted execution only. The one-shot model pilot did not enable recurring paid work.

**Local planner amendment** — [Owner-selected draft chat](../../web/README.md#manage-drafts-in-local-chat) reuses the scheduling-v1 disclosure, typed draft tools and owner ledger. A local command interpreter makes each change explicit. Each conversation binds to one browser session and refuses queued inputs. New sessions require a new chat. A grant to plan cannot issue an execution permit. The planner has no timing loop or provider access. We chose this over a cloud planning agent to keep draft content local and avoid inferred mutation authority. The tradeoff is explicit command syntax and a single supported weekly target.

**Optional model planner** — [Natural-language planning](../../web/README.md#draft-schedules-with-ollama) has its own caller identity and draft namespace. The owner explicitly selects the cloud agent. A model may propose via the existing hybrid recipe and typed tools, with no execution authority. Local policy gates disclosure of an existing draft separately from digest-bound mutation approval. Both are single-use within the active run and session. A saved model answer cannot serve as approval. The ledger checks scope and version at commit. This avoids granting a remote model implicit access to command-created drafts. It costs up to five provider requests per intent and requires timely review. [Published browser coverage](../../web/tests/schedules.py) uses scripted provider HTTP, so real model selection and latency remain unverified.

**Interruption** — A planner chat retired by restart has no dispatch authority. Allow the paired owner to settle only its exact abandoned startup run using the existing snapshot and lease check. Keep uncertain tool outcomes distinct from committed schedule revisions. Replaying a missing reply could duplicate a saved draft. See [recovery](../../web/README.md#interrupted-planner-chats) and [fault injection](../../web/tests/schedules.py).

**Evidence** — [Design](../v3-scheduling.md), [walkthrough and pilot](../v3-handoff.md), [local controls](https://github.com/ricardodemauro/AgentFletch/pull/178).
