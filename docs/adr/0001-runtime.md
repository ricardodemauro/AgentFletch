# 0001 · One typed execution loop

Recorded 2026-12-31 · Shipped locally · Supersedes none · Superseded by none

**Context** — Embedders need the same conversation behavior from a C# console, a browser or a worker.

**Decision** — Target .NET 10. Keep reusable AgentDefinition separate from AgentRunner. Use IChatClient only for model I/O, explicit typed C# tools for dispatch, and bounded run, model and tool middleware with a single continuation. A thread spans many runs and has one active run. Streaming events and the final-result convenience API share the same loop.

**Alternatives** — A framework or workflow graph would own execution policy and add a mandatory dependency. A second nonstreaming loop would require independent cancellation, control and recovery logic. The agreed library boundary keeps those decisions in core.

**Consequences** — The host supplies models and permissions. Tool calls require typed validation and correlated results. Middleware can deny continuation but cannot fork the runner. Adapters handle service-specific requests.

**Evidence** — [V1 design](../architecture.md), [runner](../../src/AgentFletch/AgentRunner.cs), [middleware](../../src/AgentFletch/AgentMiddleware.cs), [streaming](../streaming.md).
