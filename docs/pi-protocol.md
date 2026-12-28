# Pi-compatible client/server protocol (v1)

AgentFletch.Protocol implements a transport-neutral text subset. The [stdio](stdio.md) and [loopback WebSocket](websocket.md) hosts use this adapter. Full upstream client validation remains outstanding.

Use Pi's existing wire names, command/response shapes and event payloads for the supported subset. Do not create a parallel AgentFletch JSON event vocabulary, wrap these records in JSON-RPC 2.0, or add AgentFletch-specific required fields. Internal C# domain objects may differ; protocol mapping is isolated in AgentFletch.Protocol. Pi is not a runtime dependency.

## Reference pin

Target [Pi v1.11.0](https://github.com/earendil-works/pi/releases/tag/v1.11.0), released December 21, 2026, commit [968e93846beaa5c881d32ed95dd8b7be072e323f](https://github.com/earendil-works/pi/commit/968e93846beaa5c881d32ed95dd8b7be072e323f). The following definitions were inspected at that SHA.

- [RPC reference](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/docs/rpc.md)
- [Command reference](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/docs/rpc-commands.md)
- [Event reference](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/docs/json.md)
- [RPC TypeScript types](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/src/modes/rpc/rpc-types.ts)

Pi uses JSONL records: commands, responses, and asynchronous session events; its extension UI protocol is outside our subset. The reference documents also define the shared message and content-block types. Verify the exact schemas against those sources at implementation and use original C# DTOs. If copying any third-party code or fixtures, first verify license and retain required notices. Avoid copying undocumented internals. No claim of complete Pi client compatibility; tests must specify the commands, fields and client build exercised.

## Command compatibility matrix

The following matrix freezes the local candidate subset. Required rows and both mode setters are implemented. Client-supplied command IDs are optional strings, but clients should use unique IDs for concurrent requests. Correlate responses by the same ID rather than ordering. Only one response per command; a successful command response is not a successful agent run.

| Existing Pi command | v1 treatment | Behavior |
|---|---|---|
| prompt | Required, text | Accept idle input; during activity require an explicit streamingBehavior of steer or followUp; reject ambiguous busy prompt. Reply with started/queued disposition when accepted. |
| steer | Required, text | Queue during an active run; insert at the completed assistant-turn/tool boundary before the next model call. Never cancel or undo already invoked tools by implication. |
| follow_up | Required, text | Queue work after current turns and steering drain. Process the queue serially in the same session; internal runs may be distinct. |
| abort | Required | Request cancellation, await safe idle, acknowledge when settled; pending inputs remain recoverable in this implementation. See the safety difference below. |
| clear_queue | Required | Atomically remove pending steering and follow-up input and return the removed texts; cancellation of the active run is separate. |
| get_state | Required | Project sessionId, streaming state, supported queue modes, counts, and other required fields. Optional model/session file/name omitted if unavailable, no fictional model capabilities or filesystem paths. |
| get_messages | Required | Return authorized active conversation as the existing AgentMessage shape. No raw provider objects, credentials, checkpoint internals or hidden instructions. |
| new_session | Required, no parentSession | On idle with host permission, create a new thread and bind it. The fixed-session WebSocket sample denies this command. Preserve previous history. Reject parentSession branch semantics, not silently ignore. |
| set_steering_mode, set_follow_up_mode | Required supporting commands | Support the existing all/one-at-a-time values and report actual settings in get_state. Default one-at-a-time unless compatibility tests establish otherwise. |
| get_last_assistant_text | Unsupported | Returns a failed response. Read get_messages instead. |
| set_model, cycle_model, get_available_models, thinking configuration | Deferred | Provider chosen in the host's AgentDefinition. Do not claim control unavailable through configured IChatClient. |
| switch_session, fork, clone, get_entries, get_tree, export_html | Deferred | SQLite-backed state does not expose Pi filesystem session paths/branch tree. Authorized host attachment handles opening an existing thread. |
| compact, auto retry controls, extension UI, bash, arbitrary slash commands, skill/template expansion, other Pi commands | Deferred | Return an explicit failure with the existing response format, rather than inventing new events or silently executing. |

This adapter accepts omitted images or an empty array. Nonempty images, nulls in optional fields, unknown properties and slash commands fail explicitly. Standalone steer and follow_up require an active run. Images and extensions are not silently accepted; adding support is a scope decision. A host with a multimodal IChatClient is not sufficient evidence of compatible image serialization.

[SessionCommandsTests](../tests/AgentFletch.ChatFixtureTests/SessionCommandsTests.cs) exercises both values of each mode, omitted IDs, unsupported images and commands, idle queue rejection and session creation policy through both transports. The stdio host allows a fresh session. The socket remains bound to its authorized thread.

An illustrative exchange (synthetic payload, not a full trace):

```jsonl
{"id":"c-101","type":"prompt","message":"Explain the difference between a thread and a run."}
{"id":"c-101","type":"response","command":"prompt","success":true,"data":{"disposition":"started"}}
{"type":"agent_start"}
{"type":"turn_start"}
{"id":"c-102","type":"steer","message":"Keep the explanation to one paragraph."}
{"id":"c-102","type":"response","command":"steer","success":true,"data":{"disposition":"queued"}}
```

The actual host also emits the required message, queue and terminal records. Requests are accepted only after the relevant state is committed. Unsupported valid commands return one ordinary failed response using their supplied ID and command name. Malformed JSON uses Pi's parse response (no fabricated correlation ID). After acceptance, provider errors are conveyed through the normal message/event lifecycle, not as a second response. Duplicate IDs within the same connection must not cause duplicate side effects; do not interpret an ID as a persistent cross-connection idempotency key.

## Session event compatibility matrix

| Existing Pi event | AgentFletch mapping |
|---|---|
| agent_start | Internal run/episode begins. |
| turn_start, turn_end | Model response and its associated tool results; preserve Pi message shape. |
| message_start, message_update, message_end | Start, delta and final message. Use assistantMessageEvent and contentIndex for delta blocks; message_end is authoritative. |
| tool_execution_start, tool_execution_end | Actual registered tool call lifecycle correlated by toolCallId. Return compatible content/details and isError; duration only for real execution. |
| tool_execution_update | Unsupported. The typed tool contract returns a single result. |
| queue_update | Full current steering/follow-up queues when changed, using existing field names. |
| agent_end | A low-level run ended. The session emits messages and willRetry=false. Model retries finish inside the run. Queued work may still continue. |
| agent_settled | Authoritative session-level idle signal, no pending automatic continuation; aborted reflects the actual terminal outcome. |

Use the pinned message and usage structures. Preserve text deltas without cumulative message duplication, consistent contentIndex, complete tool call IDs and final messages with correct stop reason. Do not expose private reasoning or hallucinate provider-reported counts; verify how the wire schema represents unavailable usage and omit optional metadata, use documented defaults only, and never assert an estimate is actual usage. For tool calls, distinguish a proposed model call and actual invocation; an invalid or rejected call returns a correlated error result but must not imply the tool executed. Test interpretation against Pi's types rather than relying on a diagram alone.

Important: agent_end is not always the final observable completion. Follow-up or other continuation can still run. Clients waiting for all accepted work must listen until agent_settled. Pi distinguishes clearing pending work from aborting executing work. Await clear_queue acknowledgement before sending abort. The pair is non-atomic. Another client can enqueue input or the runner can claim it between commands. Reconcile pending and active work after settlement. An aborted or timed-out tool may have performed an external side effect; report uncertainty and do not replay it. Safe boundaries and the durable run state control recovery independently of the wire protocol.

### Terminal outcomes

`agent_settled` signals idle. It does **not** establish success, even when `aborted` is false. A turn can open for accepted or claimed user input before model dispatch. If the guard rejects the input or cancellation wins, the adapter closes that same turn with a sanitized assistant error or abort and empty content. This wire message records the failure and stays out of committed history. An already streaming assistant closes with the available provisional text. Once a tool turn has ended, the [pinned Pi loop](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/agent/src/agent-loop.ts#L296-L300) sends the existing messages unchanged on termination. The adapter preserves the assistant’s `toolUse` and actual results in `turn_end`, `agent_end` and committed history. It emits no additional assistant or turn.

The [pinned session events](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/src/core/agent-session.ts#L212-L218) have no separate post-turn failure field. A model-call cap or middleware failure after a successful tool result can therefore be invisible on this wire. Hosts requiring an authoritative outcome must inspect core `RunEnded.Result.Run` or the stored run status and failure. Reconcile uncertain effects before taking any further action.

## Host entry point

Create one dispatcher per store and agent and share it across all connections and transports. Authorize the thread and permission to create sessions in the host before attaching. Only expose tools, arguments, results and conversation text that are safe for these clients. The adapter excludes system instructions, provider objects, exception text and reasoning blocks. It cannot identify credentials embedded in public conversation text or tool data.

PiModel supplies one public API, provider and model identity for every assistant event and history entry. For a fixed backend use its actual public identifiers and keep the binding stable across reattachments. If middleware routes requests, use the real public identity and model alias of the routing service only when they describe every route and the existing history. These labels identify the service. They do not establish which backend served an individual request. If no common identity exists, keep those histories separate or decline attachment. Core does not persist per-request model provenance. The adapter never infers it from raw responses or exposes provider configuration.

```csharp
// store implements IQueuedAgentStore. agent is the host's AgentDefinition.
var host = new PiDispatcher(store, agent, new PiModel(api, provider, modelId));
await using var client = await host.AttachAsync(authorizedThreadId, token);
await client.DispatchAsync("""{"type":"get_state","id":"s"}"""u8.ToArray(), token);
var stateResponse = await client.ReadAllAsync(token).FirstAsync(token);
```

For an ongoing session, concurrently drain one reader per connection and await DispatchAsync for each complete UTF-8 object. The transport supplies framing. Check SessionId for the current host binding after new_session. Other attached connections retain their old thread. A session owns its runner, queue modes and serialization gate for the dispatcher lifetime. Modes reset on host restart. Limit new sessions and connection lifetime in the host. Do not run another dispatcher or writer on a live session. The store still enforces the durable lease. An observed foreign lease permits inspection only.

The decoder accepts at most 512 KiB per command, depth 16, unique properties, and at most 256 UTF-16 units per command name or ID. It rejects malformed JSON or unusable correlation with command `parse` and no ID. Empty string IDs remain distinct from omitted IDs. Each connection remembers up to 4,096 different IDs and refuses further identified commands once full. Reconnect to reset the correlation scope. Each outbound record is capped at 8 MiB and the output channel at 256 records and 16 MiB. An oversized history returns a failure. Slow readers and failed event serialization close output. Dispose the binding when the transport closes. Host-owned accepted work continues even after all readers leave. Reconcile with get_state and get_messages after authorized reattachment. No event replay.

### Session lifetime and limits

Use short, trusted local sessions. Limit the number and lifetime of sessions, transcript size, connections and command rate in the host. The dispatcher retains one session per attached thread for its lifetime, including after the last reader disconnects. Model context budgets and wire byte limits do not bound storage snapshots. SQLite materializes full history on reads, including get_state and idle abort. A prompt can read it several times. Rotate sessions before reaching host memory or storage quotas.

The connection token covers initial admission through the store's final cancellation check at commit. Once committed the host owns the episode, even if the starting response is lost. A network close can race that check. Reattach and inspect state before deciding whether to retry. A local active abort requests cancellation without loading history and still waits for settlement.

Queue mutations compare the authorized active run or unchanged idle revision and the complete pending snapshot in the store transaction. A stale observation or an oversized clear response fails without removing inputs. Retry only after reconciliation. Queue claims are published in runner order after turn_end. If another command changes the queue before publication, the dispatcher coalesces the changes into one current queue_update. Command responses remain individually correlated.

## Abort and recovery

**Intentional safety difference.** [Pi abort](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/docs/rpc-commands.md#abort) continues remaining queued messages. The adapter retains the core's recovery boundary. Cancellation requests cooperative shutdown, waits for settlement and preserves unclaimed work. Failure, interruption and the queued-run cap also stop automatic draining. A blocked tool can delay acknowledgement. If terminal storage fails, output closes without claiming idle.

After agent_settled, inspect pendingMessageCount even if aborted is false. A fresh prompt and new_session cannot bypass retained input. Use clear_queue to retrieve and remove the pending texts, or reconcile outcomes and explicitly resume. An exclusive host can call PiDispatcher.TryDrainAsync with the authorized thread and an exact idle QueueCondition. It refuses changed queues, incompatible owners, active work and uncertain invocations. Admission uses the existing runner, session modes and Pi event stream. A true return means admitted, not completed. Without a dispatcher, take the session offline and use AgentRunner.DrainAsync with the intended modes. Never resubmit an uncertain effect automatically. A queue claim can win between clear_queue and abort, so inspect history as well. These semantics differ from Pi when pending work survives cancellation.

## Source and fixture inventory

In addition to the references above, the [MIT-licensed upstream tree](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/LICENSE) was checked at the same pin. All C# code and fixtures are original. No Pi runtime or copied fixtures are included.

| Pinned path under packages/ | Contract checked |
|---|---|
| coding-agent/src/modes/rpc/rpc-mode.ts and rpc-types.ts | Response data, omitted IDs, parse failure, state and queue modes |
| coding-agent/src/core/agent-session.ts and agent/src/agent-loop.ts | Dispositions, abort, queue snapshots, initial user messages, turns and settlement |
| coding-agent/src/modes/json-event.ts and agent/src/types.ts | Wire projection drops partial snapshots and adds toolcall_start id and toolName |
| ai/src/types.ts and coding-agent/docs/message-types.md | Required usage, timestamps, pending and terminal stop reasons, text, calls and results |

[PiTests](../tests/AgentFletch.IntegrationTests/PiTests.cs) compares synthetic records structurally. GoldenText normalizes timestamps and covers acceptance through settlement, routed model labels, usage and hidden metadata. ToolProjection checks mixed text and call indices, full IDs, native results and denial. SharedSessionAndQueueBoundaries covers both mode setters, concurrent prompts, queues, state, duplicate IDs and rebinding. ClearThenArrivalThenAbort and QueueCapStopsWithDurableRecoveryAndIdleClear exercise durable recovery. The remaining cases cover malformed and unsupported input, provider failure, uncertain cancellation, backpressure and event size failure.

Live updates and completed assistant messages use available cumulative input, output and total counters. Required unavailable fields use Pi's zero initialization, including cost and cache counters. Core history has no persisted usage and uses these defaults and the stored message time. Zero defaults provide no billing information. No model catalog, optional provider identifiers beyond the required public labels, duration estimate or tool progress is generated. Mixed text following a call is held until the committed arguments are known. Error and abort messages close the provisional stream. get_messages projects committed history only.

[RestartTests](../tests/AgentFletch.IntegrationTests/RestartTests.cs) kills a file-backed runner before dispatch, during execution and after a result commit. It reopens SQLite, recovers the interrupted run and queries the dispatcher. Each recovered tool result becomes a separate toolResult in call order even when storage groups multiple results in one row. The get_state messageCount counts the messages returned by get_messages.

A Python reader following the pinned rpc.md minimal-client example reconstructed the two synthetic text deltas through agent_settled from a captured trace. No Pi CLI or TypeScript RpcClient was installed or executed. The [stdio subprocess check](stdio.md) now exercises the binary reader against the actual sample. [WebSocketTests](../tests/AgentFletch.ChatFixtureTests/WebSocketTests.cs) compares the two transports for the [exercised cases](websocket.md#verification).

## Transport design

One codec, one dispatch path, two adapters. No duplicate agent execution.

- Stdio: UTF-8 JSONL over pipes. Delimit on LF bytes only (accept preceding CR). Stdout is protocol only; logs on stderr. Bound record sizes, use incremental decoding, serialize writes, and drain output concurrently with input. EOF requests orderly shutdown with a bounded deadline and explicit termination behavior.
- WebSocket: exchange the same JSON objects as UTF-8 text messages, one object per complete message; handle fragmented frames and configurable byte bounds. No binary messages or second envelope. One ordered output writer and a concurrently reading command loop permit steering/abort while the model streams. Validate schema before dispatch. WebSocket does not imply a connection to Pi itself; it transports the compatible message subset.
- Session binding is established by the host before accepting commands; stdio startup selects a thread; WebSocket route/authorized session selection binds a thread. Do not add a custom threadId/runId field to Pi messages. get_state.sessionId corresponds to the application thread ID. Run/checkpoint IDs stay internal.
- Reference WebSocket host is local-only by default. Require authenticated and authorized session attachment before exposing it remotely, plus TLS, origin checks for browser clients, message limits, rate limits, sanitized error responses and no provider configuration supplied by untrusted clients. A client cannot choose an arbitrary file path or another user's thread by submitting a payload. Authentication is a host concern, not a Pi message field.
- One active run per thread even across both transports. Use a single authoritative input queue; concurrent commands ordered atomically. Each connection has bounded outbound buffers; on slow/failed client, disconnect rather than indefinitely accumulating output. Specify and test when a disconnect cancels an owned run versus lets a host-owned run finish. No automatic replay of partial deltas or arbitrary new run on reconnection. Reattach only to authorized state, read get_state/get_messages to reconcile completed state, and do not silently resubmit accepted input. Cross-process durable reattachment and event replay are deferred unless explicitly implemented and tested.

## Compatibility release gate

1. Pin the upstream sources and derive a fixture inventory for all required command responses and every emitted event, including error paths, text and tool messages. Compare normalized JSON structurally (optional fields, discriminators, casing, field types and IDs), not byte ordering.
2. Drive both transports with identical synthetic inputs; verify normalized command results and lifecycle event order (timestamps/generated IDs normalized). Use a fake IChatClient plus safe test tools; no network credentials.
3. Confirm prompt acceptance precedes final completion, steer reaches the next allowed boundary, follow-up does not run concurrently, clear_queue then abort handles intervening arrivals and claims, rejected calls execute zero times, and exactly one terminal settled signal per drained episode.
4. Exercise malformed JSON, unknown command, unsupported images, valid Unicode separators and split UTF-8, fragmented frames, size limits, duplicate IDs, disconnect and backpressure. Reject cross-thread access.
5. Use a real pinned Pi client or its documented RPC client test harness only for supported commands. Report what actually passed and any missing startup/session behavior; never advertise drop-in compatibility with Pi extensions, model catalogs or session files.
6. Freeze the supported subset in documentation before any v1 release; additions should map to existing upstream shapes, not incompatible inventions.
