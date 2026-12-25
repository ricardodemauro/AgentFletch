# AgentFletch v1 implementation milestones

Status: a delivery plan, not a claim that any runtime feature exists. Repository setup and local SDK/SQLite smoke testing were completed before architecture discussion; runtime implementation is not yet authorized by this design. Each milestone should use a reviewable PR, tests through the relevant public entry point, and evidence of its acceptance checks. No automatic publishing to NuGet or deployment of a network service.

See [architecture](architecture.md) and [Pi protocol subset](pi-protocol.md) for decisions. Keep the first version small; a postponed feature is not a bug.

## M0 — Design and reproducible development

- [ ] Review the architecture, package boundaries, public API sketches, Pi compatibility target and deferred scope.
- [ ] Verify .NET 10, central package management, EF Core SQLite 10 and dotnet-ef, bootstrap and Dev Container setup. Verify the SDK is usable in the actual task shell; an installer-only success does not establish that.
- [ ] Confirm project instructions and skills in the selected development environment before coding; do not publish personal instructions into the repository.
- [ ] Set up unit/integration/contract tests and CI build, format/analyzers, test and dependency audit. Use pinned supported packages and a clean restore; no model keys.
- [ ] Record exact baseline versions in dependency manifests, including a minimal Microsoft.Extensions.AI abstractions dependency only when the core needs it.

Gate: clean restore and build under .NET 10, no new warnings; trivial SQLite integration test in a disposable database; all documented setup steps verified or explicitly marked untested. Architecture reviewed before runtime changes.

## M1 — Standalone agent and model loop

Build the smallest useful implementation first.

- [ ] Immutable AgentDefinition, AgentRunner, AgentThread, Run, RunResult, event types, RunLimits and CancellationToken handling.
- [ ] In-memory store implementing the initial thread/run contract, with an ownership lease per thread.
- [ ] Use IChatClient directly for streaming; accumulate provider deltas into stable internal message content. No automatic function invocation middleware, agent framework, DI container or provider dependency in the core.
- [ ] Single run engine exposed through streaming and a final-result helper. Add a simple standalone console example with a scripted fake model.

Gate: fixed fake model emits several text deltas, one final message and one terminal event; stream and final helper agree, no duplicated text or model calls. Independent threads can run concurrently; a second active run on the same thread is rejected/queued according to documented behavior. Tests cover cancellation before/during calls, timeout, failure and exact call caps.

## M2 — Explicit typed tools and middleware

- [ ] Non-generic ITool descriptor plus ITool<TInput,TOutput>, schema generation and cached invocation bridge, explicit input validation, typed results and tool-call ID correlation.
- [ ] Sequential, bounded tool dispatch in AgentRunner using provider-native function call/result content.
- [ ] Add run, model and tool middleware contracts with stable ordering, controlled continuation and validation after rewrites. Add examples of middleware denial, model selection and logging without secrets.
- [ ] Ensure limits and cancellation cover tool calls, including long-running or non-cooperative cases. No automatic replay of side effects.

Gate: scripted client proposes a harmless tool call, which executes exactly once, receives a typed result under the same ID and answers. A middleware-denied, unknown, invalid or incomplete call invokes no tool. Multiple calls preserve order and pairing; duplicate names fail early. Fake client tests middleware order, exceptions, denial and runaway limits. No provider keys or real external actions needed.

## M3 — Durable threads, runs and conversation context

- [ ] Develop AgentFletch.Storage.Sqlite DbContext, mappings and migrations; core depends only on its store contract, not EF.
- [ ] Persist thread, ordered messages, run/checkpoint, tool invocation and queued input records. Use transactional run leases and optimistic revision checks. File-backed integration tests cover process restart, concurrent attempts and rollback.
- [ ] Select bounded context while retaining full thread history. Keep tool requests and results together; fail clearly if mandatory context exceeds limits.
- [ ] Record in-flight tool intent before execution and result/checkpoint atomically after execution; distinguish completed, failed, interrupted and unknown outcomes. Recovery cannot assume an incomplete tool did nothing.
- [ ] Add durable FIFO steering/follow-up input primitives with stable ordering and cancellation/clear behavior.

Gate: two separate file-backed sessions persist and reopen correctly, messages are not duplicated, and concurrent attempts cannot hold the same thread lease. Simulate a crash before execution, during an uncertain tool call and after result commit. No automatic tool replay or duplicate effects. Test context-budget edge cases and paired turns. No real user data in test databases.

## M4 — Pi-compatible dispatcher and stdio host

- [ ] Pin Pi v1.11.0 reference schemas and build compatibility fixtures; use original C# representations of existing wire shapes. Define exact supported subset rather than creating new event names.
- [ ] Implement transport-independent AgentFletch.Protocol codec, dispatcher, response correlation, error handling and projection from internal event stream.
- [ ] Implement prompt, steer, follow_up, abort, clear_queue, get_state, get_messages, new_session and required queue-mode support. Preserve Pi acceptance and settled semantics; handle unsupported features explicitly.
- [ ] Stdio reference executable with UTF-8 LF framing, stderr logging, bounded I/O, concurrently reading commands and writing events.
- [ ] Use a synthetic scripted model and safe native tools in a deterministic end-to-end subprocess example. Compare with pinned Pi protocol client/harness for supported operations.

Gate: client receives correctly correlated responses; text deltas reconstruct authoritative final text; tool lifecycle and IDs match; command acceptance not confused with completion; steer between turns, then follow-up; clear_queue + abort safely settles without repeating calls. Test malformed input, busy prompt, duplicate IDs, broken pipe, Unicode delimiters, oversized records and process shutdown. Publish explicit subset coverage, not full Pi compatibility.

## M5 — WebSocket reference host and parity

- [ ] Build a separate WebSocket adapter on the same dispatcher/codec, with no networking dependencies in AgentFletch core.
- [ ] Bind an authorized thread to the connection at host boundary. Local loopback by default; no public deployment. Define remote authentication/TLS/origin requirements as host integration guidance.
- [ ] Single output writer, bounded queue, fragmented frame processing, cancellation/steering during streaming, and explicit disconnect and reconnect behavior.
- [ ] Provide minimal browser or script client example to illustrate the identical records. Do not create a second client protocol.

Gate: repeat stdio contract cases on WebSockets and compare normalized records and supported behavior. Test connection interruption, state reconciliation via get_state/get_messages, backpressure, oversized or binary input, invalid origin under configured remote host policy, wrong-thread access and simultaneous attempts against the same thread across adapters. Never start a duplicate run just because a socket disconnected. Host security and error sanitization tested with disposable data.

## M6 — Release candidate, examples and quality

- [ ] Run a full review of public API, lifecycle and thread/run concurrency, security, dependencies, migrations, docs and protocol mapping.
- [ ] Document quickstarts: direct C# library, custom typed tool + middleware, SQLite persistence, stdio integration and WebSocket integration. Include no secrets, make setup runnable and examples honest.
- [ ] Test NuGet package creation locally with expected files and package dependencies (core abstractions only, storage isolated, protocol optional). Validate package references in an independent .NET 10 sample.
- [ ] Run controlled provider smoke tests only when authorized credentials and access are available; verify actual streaming/function call ID compatibility with at least one supplied IChatClient, and ideally another provider implementation. Never assume all providers behave identically.
- [ ] Document performance baselines (first useful text, model-call count, time-to-tool, final latency) using synthetic workloads; native provider latency is a separate benchmark.
- [ ] Produce release notes, known limitations and regression test results; seek release approval before publication.

Gate: CI green; deterministic tests offline, no leaked secrets, all required protocol cases verified on both transports, no framework/DI coupling in core, no unsupported protocol claims. Report tests not run, known provider/transport limitations, and deferred features. NuGet publication requires explicit decision.

## Scope guard

V1 = standalone single-agent runtime, typed native tools, streaming, bounded execution, middleware, conversation memory, EF Core/SQLite durability, and Pi-compatible subset over two transports with steering and follow-up.

Later work: multi-agent delegation/handoffs, graphs/workflows, hosted scheduling, durable approval pauses, MCP, semantic memory/RAG, live audio, built-in agent server product, additional protocol commands, DI integration, and distributed execution. Discuss a new milestone when needed; do not quietly add these to M1–M6.
