# Model middleware

Host policies on `AgentMiddleware` are optional. The runner applies them to a fresh model request. They leave the SQLite transcript, effect receipts, Pi events and owner-visible results intact. Apply the same policy on reopen. Protect those other surfaces independently.

## Limit a text result

Set `ToolResultLimit = new ToolResultLimitMiddleware(2048, ["document"])` for tools returning ordinary strings. This limits each selected successful result in both the current turn and visible history before context selection. The byte limit includes escaped JSON, preview, truncation flag and opaque reference. Treat previews as untrusted partial data. Structured results, errors, control calls, skill instructions and other tools retain their existing handling. Hosts requiring exact model-side receipt echoes should leave this off.

The reference is a locator. In a trusted host, find the expected thread, run and call in the authenticated owner's journal. Call `ReadAsync(store, receipt, reference, authorize, cancellationToken)` with that key and a current owner and grant check for that exact receipt. The check runs before reading and again before returning the original serialized output. No model-facing retrieval grant or endpoint is added. Do not substitute a client-supplied key or possession of a reference for the check.

## Clear older replaceable outputs

Set `ClearOldToolResults = new ClearOldToolResultsMiddleware(4000, 3, ["document"])` for replaceable text only. Exclude important evidence by leaving its tool out. The trigger counts original serialized UTF-8 bytes of eligible completed results in the visible frame at four bytes per estimated token. Above the threshold, preserve the latest three eligible results and replace older ones with `{"olderResultOmitted":true}` only where smaller. The per-result byte limit then applies to remaining outputs. Current work, calls, decisions in chat, skills, structured results and errors are untouched by this policy. The existing whole-context limit can still exclude entire older turns.
