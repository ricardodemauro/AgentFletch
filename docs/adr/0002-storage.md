# 0002 · Keep canonical evidence outside the model context

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — A process may stop after a tool begins and before the response is durable.

**Decision** — Keep provider-neutral store contracts in core. Use EF Core with SQLite first for private local state, journal and transactional checkpoints. Preserve the effective operation under its run and call ID. Respect cancellation, lease ownership and uncertain-effect holds across restart.

**Alternatives** — Persisting only the final answer loses the distinction between an unstarted request and an unknown effect. Replaying on missing acknowledgement risks duplication. In-memory storage is useful for disposable runs but cannot establish crash recovery.

**Consequences** — Reconcile unknown work before proceeding. Context selection can omit prior data without deleting evidence. Local hosts need private storage with reliable locks and a consistent whole-directory backup.

**Evidence** — [SQLite store](../sqlite-store.md), [durable tasks](../t05-durable-tasks.md), [operator recovery](../../web/README.md#operator-guide-for-unresolved-effects).
