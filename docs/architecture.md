# AgentFletch v1 architecture

Status: agreed scope, proposed API design for review. This is not an implementation or a promise of compatibility before the acceptance tests pass.

## Purpose

AgentFletch is a small, standalone .NET 10 library that lets C# developers define an agent, register native tools, run a conversation with streaming, and persist conversation state. LangChain is inspiration, not a port; Pi informs the optional client/server protocol. The primary developer experience is a direct C# API; a separate protocol adapter makes the runtime usable from other languages.

## Decisions

| Area | Decision |
|---|---|
| Runtime | Agent-first; one execution loop, no graph engine. |
| Models | Microsoft.Extensions.AI's IChatClient for model I/O only; no Microsoft Agent Framework runtime. |
| Tools | Explicit ITool classes, strongly typed ITool<TInput,TOutput>, non-generic registration contract. |
| Agent | Immutable AgentDefinition plus separate AgentRunner; no mutable state shared across conversations. |
| State | Persistent Thread and distinct Run; one active run per thread. |
| Output | Streaming-first IAsyncEnumerable<AgentEvent> and final-result convenience API, one engine. |
| Middleware | Typed run, model and tool boundaries. |
| Storage | EF Core 10/SQLite adapter for history, run status and safe checkpoints; core storage abstraction. |
| Memory | Thread conversation history only; configurable context selection, not semantic retrieval. |
| Configuration | Plain constructors, no mandatory DI, ASP.NET Core or host. |
| Limits | Cancellation, timeouts, bounded model/tool calls, middleware rejection. |
| Delegation | No sub-agents or handoffs in v1. |
| Integrations | Native C# tools; no MCP in v1. |
| Protocol | A deliberately limited Pi v1.11.0 wire-compatible subset; no new custom wire types or JSON-RPC 2.0 envelope. |
| Transports | Stdio and WebSocket adapters sharing the protocol codec and dispatcher. |
| Steering | Pi-compatible steer and follow_up, with queued input applied at defined boundaries. |

Deferred: workflow graphs, sub-agents, background job scheduler, durable approval pauses, autonomous handoffs, MCP, semantic memory/embeddings/RAG, provider-native live voice, hosted server product, agent registry service, built-in tools and DI extensions. The WebSocket reference adapter is not a hosted product.

## Package boundary

Existing solution and projects stay intact. New projects are proposed, not created by this document.

```mermaid
flowchart TD
  App[Embedded .NET consumer] --> Core[AgentFletch]
  Stdio[Stdio reference host] --> Protocol[AgentFletch.Protocol]
  WS[WebSocket reference host] --> Protocol
  Protocol --> Core
  Sqlite[AgentFletch.Storage.Sqlite] --> Core
  Core --> MEAI[Microsoft.Extensions.AI.Abstractions]
  Sqlite --> EF[EF Core SQLite]
```

- AgentFletch: agent definition, runner, typed tool contract, middleware, conversation/run model, checkpoint contracts, event stream, in-memory store for tests/ephemeral use.
- AgentFletch.Storage.Sqlite: EF Core entity mappings and migrations, transactions, concurrency checks and durable local persistence. No dependency from core to EF/SQLite.
- AgentFletch.Protocol: C# serialization DTOs matching supported Pi types; transport-neutral dispatcher and session binding; consumes the same AgentRunner. Not an alternate agent engine.
- Reference hosts under samples/ (or separate executables): stdio and WebSocket. The latter may use .NET hosting libraries, but never leaks those dependencies into the core. Tests reference the appropriate package.

### Minimal Microsoft dependency

Use the IChatClient interface and necessary ChatMessage, ChatOptions, ChatResponseUpdate, FunctionCallContent and FunctionResultContent types from Microsoft.Extensions.AI abstractions. The consuming application supplies its own configured IChatClient; it chooses its provider and provider package. Core does not depend on Microsoft Agent Framework, Semantic Kernel, Microsoft.Extensions.AI automatic invocation middleware, any vendor client, or any service container. Do not wrap the model client in FunctionInvokingChatClient: AgentFletch is the single owner of tool dispatch, validation and limits. Avoid automatically forwarding arbitrary provider metadata. The provider boundary may be replaced in the future without changing public protocol DTOs or persistence. Use established .NET primitives rather than inventing a dependency framework.

Reference: [Microsoft.Extensions.AI overview](https://learn.microsoft.com/en-us/dotnet/ai/microsoft-extensions-ai), [IChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.ichatclient), [FunctionInvokingChatClient](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.functioninvokingchatclient).

## Proposed public API

Names and exact signatures are sketches for implementation review, not shipped APIs.

```csharp
public interface ITool
{
    string Name { get; }
    string Description { get; }
    Type InputType { get; }
    Type OutputType { get; }
}

public interface ITool<TInput, TOutput> : ITool
{
    ValueTask<TOutput> ExecuteAsync(
        TInput input, ToolContext context, CancellationToken cancellationToken);
}

// AgentDefinition: immutable ID, instructions, IChatClient, tools,
// context policy, middleware and run limits.
// AgentRunner: explicit constructor dependencies; no service locator.
// AgentThread: conversation identity and state, not a thread of execution.
```

Illustrative usage:

```csharp
var agent = new AgentDefinition(
    id: "assistant",
    instructions: "Help the user with planning.",
    model: chatClient,
    tools: [new CalendarLookupTool(calendar)],
    limits: new RunLimits(maxModelCalls: 8, maxToolCalls: 12));

var runner = new AgentRunner(store);
var thread = await runner.CreateThreadAsync(agent.Id, cancellationToken);

await foreach (var evt in runner.StreamAsync(
    agent, thread.Id, "What's on my schedule?", cancellationToken))
{
    // Display text, tool progress and lifecycle events.
}

// RunAsync consumes the identical stream internally and returns RunResult.
```

Store access, input, cancellation and middleware contexts should expose immutable snapshots or controlled operations. Tool instances must be safe for reuse across different threads, or supplied through a documented per-run factory. Explicit metadata avoids scanning assemblies at runtime. The tool registry rejects duplicate names and ambiguous generic contracts at registration. A descriptor/adapter bridges the typed call to the untyped registry; no reflection on every invocation. Use JSON schema derived from the input type, JSON serialization with stable settings, and explicit validation for required fields/ranges; deserialization alone is not validation. Results are typed in the library, converted into model tool-result content and Pi-compatible content blocks only at boundaries. Do not invoke incomplete streamed arguments.

## Execution and lifecycle

```mermaid
sequenceDiagram
  participant C as Consumer
  participant R as Runner
  participant S as Store
  participant M as IChatClient
  participant T as Registered Tool
  C->>R: stream prompt on thread
  R->>S: acquire run + record input
  loop Bounded model/tool rounds
    R->>M: selected context + tool descriptors
    M-->>R: text deltas or complete tool calls
    R-->>C: typed events
    alt Tool call requested
      R->>S: record pending/executing call
      R->>T: validate, authorize, execute once
      T-->>R: result or error
      R->>S: atomically record result
    end
    R->>R: consume eligible steering at boundary
  end
  R->>S: commit terminal state
  R-->>C: terminal event
```

The runner owns a bounded state machine: Created, Running, Completed, Failed, Cancelled, Interrupted. Track attempt/round and every model/tool call ID. Start a run and persist its user message atomically. Permit one active run per thread, not one globally. Initially execute tool calls sequentially in declared order to keep side effects and cancellation understandable. Calls use unique IDs; keep model results paired with the original call IDs, including denied/invalid calls. No automatic replay of a tool after uncertain execution. A cancellation is cooperative and never proves an external action was undone. A tool that does not observe cancellation retains the thread's execution lease until settled or safely quarantined; no overlapping replacement run. Model retries are bounded, opt-in and only at safe boundaries; no replay after partial tool effects. Emit terminal status once and release the lease only when safe.

One internal stream carries typed C# events for run/message/tool start, text updates, results, queue changes, errors and completion. A consumer can stream deltas while work continues; final messages are authoritative. No second model loop for RunAsync. Provider-native token usage is cumulative per call and optional; do not invent cost or expose hidden reasoning. Backpressure must be bounded; abandoning a local stream cancels its owned run rather than silently leaving uncontrolled work.

### Middleware

Three typed layers (run, model call and tool call), each with its own context and continuation. Priorities/order deterministic, first registered outermost, errors observable. Middleware may validate, deny, enrich request/options, select a different IChatClient, record sanitized telemetry, or wrap bounded retry. Enforce core constraints before dispatch and validate again after any input rewrite. A continuation may execute at most once unless the runtime explicitly permits a safe retry. Middleware cannot bypass the tool registry or start parallel runs on the same thread. Default policy is no unregistered tool execution; hosting app supplies authorization for tools and thread access. No durable approval pause/resume in v1.

## Persistence and memory

Core storage contract operates on application-owned records; SQLite is the first durable backend. Proposed records:

| Record | Key fields and constraints |
|---|---|
| Thread | ID, agent definition ID/version, timestamps, revision, active run lease |
| Message | thread ID, monotonic ordinal, role, typed content, created time, run ID; unique thread/ordinal |
| Run | run ID, thread ID, accepted input, status, start/end, counters, failure kind, checkpoint revision |
| Tool invocation | run ID + call ID unique, name, validated immutable args, status, result/error, timestamps |
| Queued input | thread ID, FIFO position, kind (steering or follow-up), text/content, command correlation, lifecycle |

Use EF Core migrations, explicit UTC times and transactional compare-and-swap for lease/revision. Keep DB transactions short, never around external tool/model I/O. A tool invocation must durably record its executing state before invoking the tool; result and corresponding transcript update commit together. In-memory store obeys the same contract. If a process dies in executing state, mark uncertain/interrupted on recovery; do not rerun automatically. Persist queue acceptance before acknowledging the command and atomically claim queued input. On restart expose recoverable pending state; v1 need not automatically resume an interrupted run. An operator/application must explicitly decide how to continue, without treating unknown tool effects as failed. No event-sourced database or persistence of every token. Enforce local file permissions and secret redaction; do not persist credentials in model or protocol metadata.

History and selected model context differ: keep full completed transcript, select bounded recent complete turns including tool call/result pairs under a configurable context-policy budget. Include instructions once, newest accepted input, necessary current-turn history. If these cannot fit, return a clear limit error, not malformed truncation. Summarization is a possible future context policy; semantic memory is out of scope.

## Client integration

The protocol adapter projects runtime messages/events into the selected Pi v1.11.0 wire subset. The session ID corresponds to the internal thread, not run ID; run IDs and storage sequence are internal. Both transports bind each authorized connection to one thread/session and serialize its output. No custom protocol events to accommodate a specific client. See [Pi-compatible protocol](pi-protocol.md) for commands, lifecycle subtleties, security and compatibility gates.

## Security and non-goals

- No implicit shell/filesystem/network tools or model-selected arbitrary code. The embedding developer explicitly constructs allowed native tool instances.
- Protect caller identity and thread authorization outside the Pi payload; a string ID supplied by client is not authentication. WebSocket reference host defaults to loopback; remote deployment requires host authentication, TLS, authorization, origin checks and bounded input/output. No production multi-tenant server promised.
- Limit input bytes/depth, tool output size, model calls, tool calls, run duration, queues and event buffers; cancellation propagates. Sanitize exceptions, logs, user-visible messages and errors; retain diagnostic detail only in authorized local logs.
- No automatic side-effect retry, no automatic provider tool executor, no automatic access to tools from a provider-supplied name.
- No provider keys in source, SQLite test fixtures, API examples, telemetry or CI. Offline tests must not require network or live provider credentials.

See [milestones](milestones.md) for delivery order and release gates.

### Named local project reviews

A configured linked or background review uses the [authenticated task panel](../web/README.md#ask-another-named-agent-to-review-the-project).
It has a distinct root and a single execution owner in the existing Plans
coordinator. Angular polls the filtered parent projection and submits actions
against the observed snapshot. Ordinary Pi sessions continue to reject delegation
roots. No child receives a catalog entry or a browser connection.

The versioned root identity binds the exact workspace, actor names, fixed
Test plan → Project brief roles and Ollama GPT-OSS 120B route. A change to
these role or model semantics requires a new identity version. The registry
and explicit route grant one child, zero shared history exchanges and one
clarification. Role-specific middleware rechecks the private root and durable
task lineage. The child can only inspect files and ask its parent. Control
arguments, child history and tool results stay out of panel projections.
Parent reports are untrusted model text and can quote source material.

Delivery and checklist consent are separate. Only a fresh owner command
after successful result delivery can authorize one parent checklist update.
A claimed interrupted run or uncertain effect cannot be replayed on reopen.

A separate `detached` permission selects a distinct root identity and
the existing host-managed DelegationWorker. Only newly created or explicitly
reopened roots enter its live runner. An inspection runner checks archived
roots without admitting work. The worker owns delivery, including automatic
or requested wakes. An ordinary parent message offers no tools and its stop
signal belongs only to that admitted run. Cancellation is bound to the
observed snapshot and exact task ID. No browser action addresses a child
thread directly.

### Named same-thread reviews

The independent `handoff` permission selects the existing Reviews coordinator
and the runner's two-switch handoff policy. The versioned root marker binds
the workspace, exact pair and fixed roles. One conversation changes owner
twice. Each switch consumes a new run on that thread. No worker or task
record participates. Only the bounded brief crosses to the recipient, with
zero shared exchanges. The provider adapter matches receipts in the active
frame, since the same call ID can occur in different runs.

The panel checks both committed transitions against their final control
receipts, even when the recipient first invokes file tools. It shows the
original request, transition status and returning lead's final report.
Only a fresh owner command after that report can authorize a checklist
write. The existing queue conflict and unclaimed continuation rules apply.
