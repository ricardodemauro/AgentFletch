---
name: agentfletch-design-review
description: Use for independent AgentFletch v1 architecture and software design review, issue 21 readiness or re-review of corrective PRs.
---

1. Check [issue #21](https://github.com/ricardodemauro/AgentFletch/issues/21) prerequisites against the [milestones](../../../docs/milestones.md). Record exact SHA and reviewer independence. Label partial reviews and self-checks explicitly. Keep the gate open until an independent reviewer checks the complete baseline.
2. Read source and tests against the [architecture](../../../docs/architecture.md). Trace a public run through model, tool, persistence and both transports, including cancellation and recovery. Check ownership, disposal, immutable state, bounded output, duplicate effects, error contracts and dependency direction.
3. Apply SOLID to concrete change scenarios. Can a new tool or store preserve behavior without editing unrelated code? Assess cohesion, substitutability, small interfaces and composition. Check whether registry, middleware, transaction boundaries and shared codec simplify real variation. Flag duplication, leaks and speculative abstractions. Avoid style churn, new frameworks and v2 work.
4. Report severity, file and method, evidence, consequence, smallest remedy and regression test per finding. Separate blockers from accepted or deferred risks with rationale. Link corrective PRs and independently [verify](../agentfletch-verify/SKILL.md) the resulting SHA. Record the independent review decision separately from CI. Require approval from the project owner or an authorized reviewer for the exact tested head and passing checks before merge.
