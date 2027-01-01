# 0007 · Keep a fixed tool catalog and disclose privileged schemas on demand

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Frequent calls need predictable access and specialized workflows need narrowly scoped operations.

**Decision** — Keep granted filesystem primitives and write_todo direct. Hybrid agents receive list_skills, load_skill and call_tool. A settled load discloses schemas for this run only. Map the proxy to the underlying typed registration, validate arguments and permissions again, and correlate the native receipt with the outer call ID. Do not transfer the loaded set to another run.

**Alternatives** — Dynamic native registration changes declarations mid-run. Copying every schema into the system prompt discloses unnecessary capabilities. A second dispatcher would duplicate middleware and effect settlement.

**Consequences** — Discovery and loading consume budget. Small tool sets can cost more. Treat malformed proposals, typed refusal and uncertainty separately. The skill text does not authorize dispatch. Existing direct SDK contracts require explicit migration.

**Evidence** — [Fixed catalog](../fixed-tool-catalog.md), [discovery](https://github.com/ricardodemauro/AgentFletch/pull/197), [typed dispatch](https://github.com/ricardodemauro/AgentFletch/pull/199). See the [scheduling](https://github.com/ricardodemauro/AgentFletch/pull/200), [delegation](https://github.com/ricardodemauro/AgentFletch/pull/201) and [research](https://github.com/ricardodemauro/AgentFletch/pull/202) integrations. Tasks [H1](https://github.com/ricardodemauro/AgentFletch/issues/182), [H2](https://github.com/ricardodemauro/AgentFletch/issues/183), [H3](https://github.com/ricardodemauro/AgentFletch/issues/184), [H4](https://github.com/ricardodemauro/AgentFletch/issues/185) and [H5](https://github.com/ricardodemauro/AgentFletch/issues/186).
