# Model middleware

Host policies on `AgentMiddleware` are optional. The runner applies them to a fresh model request. They leave the SQLite transcript, effect receipts, Pi events and owner-visible results intact. Apply the same policy on reopen. Protect those other surfaces independently.

## Limit a text result

Set `ToolResultLimit = new ToolResultLimitMiddleware(2048, ["document"])` for tools returning ordinary strings. This limits each selected successful result in both the current turn and visible history before context selection. The byte limit includes escaped JSON, preview, truncation flag and opaque reference. Treat previews as untrusted partial data. Structured results, errors, control calls, skill instructions and other tools retain their existing handling. Hosts requiring exact model-side receipt echoes should leave this off.

The reference is a locator. In a trusted host, find the expected thread, run and call in the authenticated owner's journal. Call `ReadAsync(store, receipt, reference, authorize, cancellationToken)` with that key and a current owner and grant check for that exact receipt. The check runs before reading and again before returning the original serialized output. No model-facing retrieval grant or endpoint is added. Do not substitute a client-supplied key or possession of a reference for the check.

## Clear older replaceable outputs

Set `ClearOldToolResults = new ClearOldToolResultsMiddleware(4000, 3, ["document"])` for replaceable text only. Exclude important evidence by leaving its tool out. The trigger counts original serialized UTF-8 bytes of eligible completed results in the visible frame at four bytes per estimated token. Above the threshold, preserve the latest three eligible results and replace older ones with `{"olderResultOmitted":true}` only where smaller. The per-result byte limit then applies to remaining outputs. Current work, calls, decisions in chat, skills, structured results and errors are untouched by this policy. The existing whole-context limit can still exclude entire older turns.

## Summarize older replies

`ConversationSummary = new ConversationSummaryMiddleware(2, 1024, selectLines)` keeps at least two recent runs and the entire user message. It offers only older, completed, ordinary text replies to a trusted pure local selector. No handoff, linked task, host turn or tool turn participates. Select existing lines in ascending zero-based order, keeping facts, decisions, pending work, qualifications and uncertainty together. Return an empty array if unsafe. The runner labels the assistant excerpt as partial with its source ordinal and line numbers. It accepts no invented text. Invalid selections and replies above 64 KiB or 512 lines retain the ordinary context policy. Semantic fidelity depends on the selector. Use this only with known formats and never derive authority from excerpts.

## Budget the final model request

For example, `ContextBudget = new ContextBudgetMiddleware(8192, 1536, 3)` estimates payload bytes at three bytes per token, rounds up and reserves 1,536 output tokens. It counts the effective identity and instructions, visible tool schemas, projected messages including skill results and call IDs, plus fixed framing estimates (16 bytes per message or result and 32 per call or declaration). Excess returns `ContextLimit` before that dispatch. This estimate supplements the existing byte limit. It cannot measure provider-specific tokenization, set a provider output cap or establish billed usage. Configure actual provider limits separately.

## Stop consecutive loops

`LoopDetection = new LoopDetectionMiddleware(3, ["poll_status"])` stops the fourth consecutive identical effective call after three identical results or rejections. It compares argument objects in ordinal key order after middleware and proxy normalization, retaining array order and numeric spelling. Different arguments or a changed outcome reset the streak. Explicit polling exemptions use native names. The runner records a paired refusal for the blocked call and remaining batch and ends with the limit failure. State is per run. This detects consecutive stalls only, and never substitutes for idempotency, approval or the existing call and time limits.

## Distinguish refusal from uncertainty

`ToolErrors = new ToolErrorMiddleware()` applies the hybrid error contract to ordinary agents. Invalid input returns a safe correction with `executed:false`. A tool may successfully return a typed refusal, so check the actual result before relying on evidence. Lost settlement gives `uncertain_effect` with unknown execution and no retry. The runner refuses new ordinary dispatch on a thread with an unresolved uncertain receipt while the policy is enabled. Keep it enabled on reopen. Linked work retains its existing explicit clearance workflow. Middleware grants no clearance.

## Require owner confirmation

Set `ToolPolicy = new ToolPolicyMiddleware(["edit_file"], lookup)`. Use effective native names, including those behind the proxy. The host owns the authenticated decision store. In a final tool callback, match a single-use owner-approved change against the exact operation, atomically bind that decision to the newly assigned thread/run/call, and save `ToolApproval.For(owner, grantRevision, agent.Id, context)`. Alternatively obtain explicit confirmation during that callback. A model proposal, tool output or digest alone cannot approve anything.

The lookup receives only the receipt key. It must return null for a different owner, expired or revoked decision, stale resource revision or unavailable evidence. It must be fast, safe to repeat and independent of user/model claims. The runner compares the exact effective JSON digest and binding before the executing checkpoint and checks again immediately before invocation. A late change retains uncertainty and blocks further ordinary runs with this policy on reopen. Keep native revision checks and effect fencing at the destination. No callback can atomically revoke an already dispatched operation.

## Inspect sensitive boundaries

`SensitiveData = new SensitiveDataMiddleware(containsSensitive)` uses a trusted local detector on core model inputs, assembled replies, call identifiers and names, and effective arguments including JSON keys and decoded values after rewrites. A positive match or detector exception denies passage. This opt-in buffers text within existing response limits and emits one delta per approved text block only after a complete valid response. Failed responses do not echo rejected IDs. Tool evidence and owner events remain private host data. A selected result is checked before shortening to avoid sending a partial marker.

This is a per-field check, including fragments assembled within a text block. It cannot detect arbitrary encodings or secrets distributed across separate fields. Do not log detector inputs. Independently protect storage, owner event consumers and any data added inside provider adapters after the core check, such as web checklist augmentation.

## Observe settlement

Set `Telemetry = new RunTelemetryMiddleware(record => queue.TryWrite(record))` with a fast, local, nonblocking sink. After a runner execution settles, the callback receives internal thread and run IDs, status, counts, elapsed time and per-dispatch measurements. Attempt durations include model middleware exit. Estimated input comes from the optional context budget. Reported usage stays null when unavailable. No tool arguments, provider call IDs, labels, exception text or raw content are included. Treat correlation IDs as private metadata. Observation is best-effort and sink exceptions do not alter settlement. Disposal before execution, storage failure or process loss can leave a gap. Never authorize a replay from absent telemetry.

## Compare repeatable cases

Run `python3 scripts/verify-packages.py` on a restored checkout. The [package matrix](../tests/PackageConsumer/MiddlewareMatrix.cs) repeats each fixed script twice per configuration with a fresh store and agent. Both configurations measure the same estimated input and durations. The configured path adds result limiting, structured errors and loop detection. Compare native invocations with journaled proposals.

| Script | Expected evidence |
|---|---|
| Wrong argument, correction, lookup, final answer | Zero executions for the invalid proposal, one corrected lookup, version survives compression, lower estimated input |
| Repeated identical invocation and result | Baseline executes three, configured blocks the third and stops |
| Lost completion after possible execution | Both stop after one invocation with an uncertain receipt |

The sibling [SQLite parity cases](../tests/AgentFletch.IntegrationTests/DeferredToolTests.cs) cover direct and deferred correction, typed unavailability and uncertain settlement after reopen. These are scripted mechanics. No speed or model-quality claims follow from them.

For a separate live comparison, pin the exact model revision and tariff, use synthetic data in fresh isolated threads and verify the tool schema and profile before each case. Compare one read-only lookup with the same fact near the beginning of a long result, baseline versus configured, once each. Limit each thread to two model requests, one local lookup, 8,192 input bytes and reported input tokens per request, 1,536 output tokens including reasoning, and 80 seconds per settled exchange. In the isolated controller allow 180 seconds per arm including account reconciliation. Keep ordinary profile timeouts unchanged. Reserve an estimated $0.10 for at most four requests per model after checking current prices and credit. Require quiet account snapshots and settle each request with the existing ledger, usage and rate checks before proceeding. Stop on ambiguity or mismatches. Do not automatically switch models. Score tool choice, correction when applicable, factual task completion, refusal handling, counts, elapsed time, actual reported tokens and reconciled charges separately from estimates. Keep only safe aggregate evidence. A different model requires its own preflight. No real side effects, recurring jobs or external tools.
