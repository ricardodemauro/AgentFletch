# Architecture decisions

This [decision catalog](https://github.com/ricardodemauro/AgentFletch/issues/198) records design choices and where to verify them. A decision can be accepted before its implementation ships. “Shipped locally” means integrated into the source tree for local use. A public release, live provider acceptance and hosted operation each require separate evidence. Dates record the backfill. Alternatives summarize the architectural trade-offs retrospectively unless the linked design records a prior choice.

| ID | Decision | Status |
|---|---|---|
| 0001 | [One typed execution loop](0001-runtime.md) | Shipped locally |
| 0002 | [Keep canonical evidence outside the model context](0002-storage.md) | Shipped locally |
| 0003 | [Separate wire compatibility from application controls](0003-clients.md) | Shipped locally |
| 0004 | [Match ownership to the delegation mode](0004-delegation.md) | Shipped locally |
| 0005 | [Separate schedule intent, timing and execution](0005-schedules.md) | Shipped locally |
| 0006 | [Discover public identities without granting authority](0006-authority.md) | Shipped locally |
| 0007 | [Keep a fixed tool catalog and disclose privileged schemas on demand](0007-disclosure.md) | Shipped locally |
| 0008 | [Extend native middleware without editing the journal](0008-middleware.md) | Shipped locally |
| 0009 | [Separate deterministic acceptance from live evidence](0009-evidence.md) | Shipped locally |
| 0010 | [Reserve each model awakening before dispatch](0010-provider-recurrence.md) | Offline ledger implemented, activation proposed |
| 0011 | [Optional PostgreSQL storage](0011-postgresql.md) | Accepted, offline conversation mappings only |
| 0012 | [One paired workspace with permanent Settings](0012-owner-workspace.md) | Accepted, Providers and Agents |
| 0013 | [Agent capabilities and workspace disclosure](0013-workspace-sharing.md) | Accepted, synthetic two-adapter boundary only |

## Review practice

For each material architecture change, use the [template](TEMPLATE.md) to add a decision or supersede an existing one. Keep the old rationale and link both directions. Update the index and link the governing issue, implementation and verification. Reviewers check layer ownership, alternatives, authority and recovery effects, backward compatibility and evidence status. A roadmap or passing mock alone cannot establish live acceptance.

## Scope and open evidence

The [V1 milestones](../milestones.md) record the original scope. See the [V2 handoff](../v2-handoff.md) and [V3 walkthrough](../v3-handoff.md) for later boundaries. Full live linked and detached browser delivery, the revised Skill Author workflow with a real model, and verified live retrieval remain open. Voice, semantic memory and permanent hosting are deferred. These records make no license change or release decision.

Use **proposed** for an unsettled option, **accepted** for a selected design awaiting implementation, **shipped locally** for merged source, **deferred** for later work, and **superseded** for an older record with a named replacement. Track live evidence separately.
