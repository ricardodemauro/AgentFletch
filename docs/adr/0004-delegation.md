# 0004 · Match ownership to the delegation mode

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Passing control, waiting for a specialist and continuing independently require different cancellation and history rules.

**Decision** — Handoff changes the active registered owner within one thread and returns to the original owner. Linked work uses a separate child thread and task ID. Detached work uses app-managed Workers and optional parent wake delivery. Children ask their parent. Detached cancellation targets a specific task ID. Bind workspace access, skills and operations to each role explicitly.

**Alternatives** — Treating every request as a transfer would expose the same thread to independent workers. Automatically inheriting parent permissions would make an assignment an escalation path.

**Consequences** — The application must present the correct mode, parent queue and history. A scoped brief and approved history are data only. Parent abort does not terminate detached work. Full live linked and detached browser delivery remain unverified.

**Evidence** — [Registry](../v2-design.md), [handoff](../t02-handoff.md), [linked](../t03-linked-delegation.md), [detached](../t04-detached-workers.md), [filesystem](../filesystem-tools.md).
