# 0013 · Agent capabilities and workspace disclosure

Accepted 2027-01-02 for [#257](https://github.com/ricardodemauro/AgentFletch/issues/257). Extends [0006](0006-authority.md) and [0012](0012-owner-workspace.md). The native paired host supports an explicitly selected single-file export. Acceptance uses synthetic data only.

## Decision

The registered AgentDefinition owns the tools, schemas, instructions, skills, limits and policy. Model selection changes the adapter. A route advertises whether it can represent the required calls and modalities. If it cannot, fail before sending. Never drop tools, add tools, simulate a result or silently switch models.

Local is the default. Reading and sending require separate owner decisions. Bind a read to a paired owner session, immutable agent binding and operator export generation. Bind disclosure to that read, the reviewed data, the exact destination, model and live credential generation. Rotate any one and review again. The generation represents one session configuration, with no claim that an account or tenant was independently identified. A verified account change must retire the generation. Persist history and receipts, never restart authority.

The host must check the **entire** request on every model call. Approving one read does not authorize prior conversations, queued messages, delegated tasks, memory, recipe text or additional results. Treat file content as untrusted data. Validate before handing off headers, again at body serialization, and before releasing results. Revocation stops future sends. Bytes already sent cannot be recalled. Preserve uncertain effects and never replay them automatically.

## First boundary and evidence

The paired host and ProviderFixture use ReviewedReader. Its existing local ticket and a separate simulated Google approval exercise the same saved revision, typed tool, AgentRunner and SQLite store. The host permits a new thread, reviewed system text and question, one README read and one exact correlated result. Both adapters have two requests, 512 output tokens per request and 16 KiB serialized bodies including any provider continuation signature. The daemon digest is local inventory evidence only. Hosted identities use fixed routes and a credential generation.

Run the published ProviderFixture with `--single-read` on a disposable Linux filesystem. [SingleReadCheck](../../web/tests/ProviderFixture/SingleReadCheck.cs) owns the loopback receiver. [SharedReadCheck](../../web/tests/ProviderFixture/SharedReadCheck.cs) uses the Gemini serializer with an in-process terminal receiver. They compare the actual declaration and check revocation, receipt integrity and reopen. No real key, cloud delivery or new browser route. The ordinary tool-free Ollama session adapter remains ineligible.

## Consequences and next gates

A provider-specific permission list would duplicate authority. Checking only tool execution would miss disclosure through later history. A shared host check keeps provider serialization separate and makes unsupported combinations explicit.

The [paired synthetic fixture](../../web/tests/ProviderFixture/ReadBrowser.cs) separates local read approval from disclosure. The first nonce is scoped to the session, generation and fixed synthetic export. The second binds the exact preview. Neither survives restart. The [Chrome check](../../web/tests/reader_ci.py) runs against a scripted loopback receiver on the ordinary CI filesystem.

Legacy and mixed transcripts stay local. An ordinary assistant reply or a working summary can retain file facts after the tool result leaves context. The [restart check](../../web/tests/ProviderFixture/LocalHistoryCheck.cs) rejects both projections even with a separate approval for a fresh context. No marker or keyword inspection decides access.

The native [review-reader launch](../../web/Demo/START-HERE.md) uses the existing prepared private manual export. A separate immutable profile has one read and no ordinary dispatcher. Assign it in Agents. Its cancellable session lifetime ends on archive, edit, sign-out or process exit. Each request binds a fresh offer to the active revision, host export generation, session and credential generation. Local approval opens and pins the file. A second random nonce authorizes exactly the displayed request until the original two-minute expiry. Removing the provider or cancelling ends pending and running disclosure. Bytes already handed off cannot be recalled. Only the selected tool-capable session adapter receives the reviewed context. Configuration does not generate a model request. Local setup and send require inventory checks. All conversations from this profile are read-only, including after restart.

The initial content contract is one printable ASCII line terminated by LF, at most 1024 bytes. Keep the private tree stable. A new export or process requires a new owner assignment. Legacy local reader revisions cannot be converted into model grants. User-configured compatible endpoints require a separate reviewed HTTPS origin, address and certificate policy with no redirects, credential forwarding or fallback. No arbitrary folder registration or endpoint is enabled here.
