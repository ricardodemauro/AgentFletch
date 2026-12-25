# Pi-compatible client/server protocol (v1)

Status: proposed compatibility target, no wire implementation or compatibility claim yet.

Use Pi's existing wire names, command/response shapes and event payloads for the supported subset. Do not create a parallel AgentFletch JSON event vocabulary, wrap these records in JSON-RPC 2.0, or add AgentFletch-specific required fields. Internal C# domain objects may differ; protocol mapping is isolated in AgentFletch.Protocol. Pi is not a runtime dependency.

## Reference pin

Target [Pi v1.11.0](https://github.com/earendil-works/pi/releases/tag/v1.11.0), released December 21, 2026, commit [968e93846beaa5c881d32ed95dd8b7be072e323f](https://github.com/earendil-works/pi/commit/968e93846beaa5c881d32ed95dd8b7be072e323f). Use the pinned definitions rather than mutable main:

- [RPC reference](https://github.com/earendil-works/pi/blob/v1.11.0/packages/coding-agent/docs/rpc.md)
- [Command reference](https://github.com/earendil-works/pi/blob/v1.11.0/packages/coding-agent/docs/rpc-commands.md)
- [Event reference](https://github.com/earendil-works/pi/blob/v1.11.0/packages/coding-agent/docs/json.md)
- [RPC TypeScript types](https://github.com/earendil-works/pi/blob/v1.11.0/packages/coding-agent/src/modes/rpc/rpc-types.ts)

Pi uses JSONL records: commands, responses, and asynchronous session events; its extension UI protocol is outside our subset. The reference documents also define the shared message and content-block types. Verify the exact schemas against those sources at implementation and use original C# DTOs. If copying any third-party code or fixtures, first verify license and retain required notices. Avoid copying undocumented internals. No claim of complete Pi client compatibility; tests must specify the commands, fields and client build exercised.

## Command compatibility matrix

All rows are planned, unimplemented. Client-supplied command IDs are optional strings, but clients should use unique IDs for concurrent requests. Correlate responses by the same ID rather than ordering. Only one response per command; a successful command response is not a successful agent run.

| Existing Pi command | v1 treatment | Behavior |
|---|---|---|
| prompt | Required, text | Accept idle input; during activity require an explicit streamingBehavior of steer or followUp; reject ambiguous busy prompt. Reply with started/queued disposition when accepted. |
| steer | Required, text | Queue during an active run; insert at the completed assistant-turn/tool boundary before the next model call. Never cancel or undo already invoked tools by implication. |
| follow_up | Required, text | Queue work after current turns and steering drain. Process the queue serially in the same session; internal runs may be distinct. |
| abort | Required | Request cancellation, await safe idle, acknowledge when settled; queued input has Pi-defined continuation behavior. |
| clear_queue | Required | Atomically remove pending steering and follow-up input and return the removed texts; cancellation of the active run is separate. |
| get_state | Required | Project sessionId, streaming state, supported queue modes, counts, and other required fields. Optional model/session file/name omitted if unavailable, no fictional model capabilities or filesystem paths. |
| get_messages | Required | Return authorized active conversation as the existing AgentMessage shape. No raw provider objects, credentials, checkpoint internals or hidden instructions. |
| new_session | Required, no parentSession | On idle, create a new thread and bind it. Preserve previous history. Reject parentSession branch semantics, not silently ignore. |
| set_steering_mode, set_follow_up_mode | Proposed supporting commands | Support the existing all/one-at-a-time values and report actual settings in get_state. Default one-at-a-time unless compatibility tests establish otherwise. |
| get_last_assistant_text | Optional after required commands | Exact existing response shape; no additional protocol type. |
| set_model, cycle_model, get_available_models, thinking configuration | Deferred | Provider chosen in the host's AgentDefinition. Do not claim control unavailable through configured IChatClient. |
| switch_session, fork, clone, get_entries, get_tree, export_html | Deferred | SQLite-backed state does not expose Pi filesystem session paths/branch tree. Authorized host attachment handles opening an existing thread. |
| compact, auto retry controls, extension UI, bash, arbitrary slash commands, skill/template expansion, other Pi commands | Deferred | Return an explicit failure with the existing response format, rather than inventing new events or silently executing. |

Image inputs are valid Pi wire content, but v1 text-only hosts may explicitly reject nonempty images with the existing failure response. Images and extensions are not silently accepted; adding support is a scope decision. A host with a multimodal IChatClient is not sufficient evidence of compatible image serialization.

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
| tool_execution_update | Emit only if a tool supplies real partial results; no fabricated progress. |
| queue_update | Full current steering/follow-up queues when changed, using existing field names. |
| agent_end | A low-level run ended. Queued work may still continue. |
| agent_settled | Authoritative session-level idle signal, no pending automatic continuation; aborted reflects the actual terminal outcome. |

Use the pinned message and usage structures. Preserve text deltas without cumulative message duplication, consistent contentIndex, complete tool call IDs and final messages with correct stop reason. Do not expose private reasoning or hallucinate provider-reported counts; verify how the wire schema represents unavailable usage and omit optional metadata, use documented defaults only, and never assert an estimate is actual usage. For tool calls, distinguish a proposed model call and actual invocation; an invalid or rejected call returns a correlated error result but must not imply the tool executed. Test interpretation against Pi's types rather than relying on a diagram alone.

Important: agent_end is not always the final observable completion. Follow-up or other continuation can still run. Clients waiting for all accepted work must listen until agent_settled. Pi distinguishes clearing pending work from aborting executing work. Await clear_queue acknowledgement before sending abort. The pair is non-atomic. Another client can enqueue input or the runner can claim it between commands. Reconcile pending and active work after settlement. An aborted or timed-out tool may have performed an external side effect; report uncertainty and do not replay it. Safe boundaries and the durable run state control recovery independently of the wire protocol.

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
