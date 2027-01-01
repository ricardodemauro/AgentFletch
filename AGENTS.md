# Working on AgentFletch

The user controls scope, material design decisions and the merge gate. Confirm the exact base SHA and inspect local changes before editing. Follow the agreed [v1 architecture](docs/architecture.md) and [milestones](docs/milestones.md). Check source and tests for what exists. Keep unrelated work and v2 out of the diff.

Keep one C# execution loop in core. Use IChatClient for model I/O only. Keep EF Core in Storage.Sqlite, provider SDKs in approved test projects or the consuming app, Pi mapping in the protocol adapter and hosting in transports. Use deterministic fixtures without live providers or spend.

## Dependencies

Get explicit project owner sign-off before adding any third-party library or NuGet package, including test-only references and direct references bringing transitive packages, or changing dependency versions. Pause that part and report name, version, purpose, license, alternatives, transitive footprint and rationale. Continue independent work. Existing approved pins may be used in their agreed layers, as may the .NET standard library and shared framework. Never bypass review by downloading code, vendoring or replacing an SDK.

## Checks and review

Read the applicable guides directly if skill discovery is unavailable.

- [Verify](.agents/skills/agentfletch-verify/SKILL.md) the user entry point, dependency graph and exact commit against CI.
- Check [runtime](.agents/skills/agentfletch-runtime/SKILL.md) invariants for execution and storage changes.
- Check [Pi compatibility](.agents/skills/agentfletch-pi-protocol/SKILL.md) for wire or transport changes.
- For material architecture changes, add or supersede an [architecture decision record](docs/adr/README.md). Verify its status, alternatives, consequences and evidence during review.
- Apply the [independent design review](.agents/skills/agentfletch-design-review/SKILL.md) at the design gate.

Report evidence and gaps. No shortcuts, disabled tests, unreviewed changes to main, release or deployment. Merge only when the project owner or an authorized reviewer has approved the exact tested head and all required checks pass; do not bypass the review gate.
