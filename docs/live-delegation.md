# Phase A · Ordinary conversation and one native lookup

Design for [#56](https://github.com/ricardodemauro/AgentFletch/issues/56)
from [6eb97858](https://github.com/ricardodemauro/AgentFletch/commit/6eb97858d914c79a35b91cfad66900eb635011d6).
Independent design approval is required before coding. Review the implementation
and authorize the exact bounded run separately before live use.

## One sequential path through the packaged console

Keep mocks for all unit, ordinary integration, regression and CI tests. Reserve
real APIs for final acceptance or separately justified indispensable checks.
After audited restore use [delegation.py](../scripts/delegation.py) as today.
Proposed opt-in command for the printed DLL, with a candidate subject to review

```sh
dotnet "<printed-path>/Delegation.dll" --live openrouter-free --model google/gemma-4-31b-it:free --phase A
```

Keep the loopback default even with credentials configured. Reject other flags,
reopen, audit and endpoint overrides in live mode. In [Program.cs](../samples/Delegation/Program.cs)
branch before ChatServer. Use one ordinary `new AgentRunner(store)`, private
fresh SQLite, one IChatClient and fixed synthetic user goals. No delegation
routes, workers, orchestration script, forced calls or scripted model replies.
Keep [package verification](../scripts/verify-packages.py), explicit source
list, cold cache, feed hashes and exact assets. Use existing local packages,
Microsoft.Extensions.AI.OpenAI 10.11.1 and OpenAI 2.14.0. No core changes,
new references or alternate execution loop.

| Order | POST limit | Evidence required before advancing |
| --- | ---: | --- |
| 1. Text | 1 | With no tools and `RunLimits(1, 0)`, ask for a short description of a fictional shipment with a fresh random tracking reference. Require relevant text, true streaming as defined below and committed history. |
| 2. Recall | 1 | Same thread and limits, distinct run. Ask for the reference without repeating it. Verify it occurs in prior SQLite and outbound history, absent from new input and instructions, and is recalled correctly. |
| 3. Lookup | 2 | Fresh ordinary thread, `RunLimits(2, 1)`, one typed read-only directory tool. Ask for entry 7's reference. Verify the complete two-request chain below. |

Fully consume StreamAsync. Per turn require one RunStarted, matching event
IDs, normal message completion, one terminal RunEnded with Completed status,
expected thread, distinct run ID, exact model and tool counts, no errors or
rejections. Read back committed inputs and outputs, unchanged prior history
and no active run. Stop at the first failure, skip or inconclusive result.

For lookup require exactly one raw function call with a unique nonempty ID,
the registered name and only the integer argument `{"id":7}`. Reassemble
fragments and reject duplicates or malformed JSON. Before invocation compare
the validated proposal with the adapter's FunctionCallContent in a sample
DelegatingChatClient. Require identical ID, name and typed arguments. Check
ToolContext and typed input at entry. Generate an unpredictable code inside
the native tool only. Require one actual execution, ToolStarted with true
Dispatched and successful ToolEnded. Verify exactly one matching assistant
call and tool result by ID and value in POST two before sending and in
committed history. Require the code in the final text and no further call.

## One nonrenewable allowance

Bind one approval to one build hash, model, provider endpoint and private
attempt ledger. Across **all processes combined** allow at most four completion
POST attempts, four catalog GETs and 2,048 generated tokens (512 per POST).
Use one exclusive ledger owner. Persist each reservation before dispatch,
including the full output allowance. Count failed and ambiguous attempts.
Reject concurrent, missing, corrupt or reused approval state. A restart,
fix or provider switch never replenishes the allowance. No retries. Require
separate bounded authorization for any repeat or later phase.

One network operation at a time. Limit request JSON to 32 KiB, catalog to
16 MiB and SSE to 256 KiB. Allow 10 seconds per GET, 45 seconds per POST
including body and three minutes overall. Close dispatch on cancellation,
timeout, early disposal or uncertain accounting. Reconcile every reservation
before declaring success. Unknown usage stays unknown and blocks progress.

## Verify the route before every POST

- Require prior evidence of a specific reviewed OpenRouter endpoint slug,
  its unambiguous returned provider identity, tool and streaming capabilities,
  and an account with no [BYOK](https://openrouter.ai/docs/guides/overview/auth/byok),
  plugins, search, paid defaults, overrides or fallback. If an endpoint
  cannot be uniquely constrained or identified, skip before inference.
- Use only the managed HTTPS proxy. Bind the OPENROUTER_API_KEY network-secret
  placeholder exclusively to POST https://openrouter.ai/api/v1/chat/completions.
  Never read the real key. Require unauthenticated GET https://openrouter.ai/api/v1/models
  before each POST. If proxy injection cannot distinguish the two, stop.
  No other destinations, redirects, direct bypass, alternate clients or key calls.
- Require a unique exact [Gemma 4 31B free](https://openrouter.ai/google/gemma-4-31b-it:free)
  catalog match with tools, sufficient context and explicit exact zero prompt
  and completion prices. Reject unknown, duplicate, malformed or nonzero
  prices without rounding. Only the omitted optional request fee may count
  as zero under [provider routing](https://openrouter.ai/docs/guides/routing/provider-selection).
- Follow [Loopback.Adapt](../tests/AgentFletch.ChatFixtureTests/Loopback.cs)
  for ChatClient, AsIChatClient, HttpClientPipelineTransport and ClientRetryPolicy(0).
  Leave Loopback intact and runner RetryOnce off. A sample-only DelegatingHandler
  validates the final bounded wire JSON with System.Text.Json.
  [ModelAttempt](../src/AgentFletch/ModelAttempt.cs) supplies temperature and
  tools only. Inject exactly one numeric `max_completion_tokens: 512` at
  this boundary. Reject existing limits, duplicate keys, caller routing and
  unreviewed fields. Allow only the pinned streaming text/function shape
  with usage reporting. Revalidate final bytes with this provider object,
  substituting only the approved exact slug. Never send the placeholder.

```json
{"provider":{"only":["<reviewed-exact-endpoint-slug>"],"max_price":{"prompt":0,"completion":0,"request":0},"allow_fallbacks":false,"require_parameters":true}}
```

SDK retry settings and handler counts alone cannot exclude underlying
HttpClient or proxy replay. Verify the actual pinned transport offline
against a counting loopback peer under stale connections, resets and
partial sends. Require a reviewed no-replay path including proxy guarantees.
If a single reservation can yield multiple sends or proof is unavailable,
disable live mode. Never probe safety with inference.

## Streaming and per-request accounting

Record each POST separately at the HTTP boundary. [AgentRunner](../src/AgentFletch/AgentRunner.cs)
returns the latest response usage. Require exact model and mapped provider,
one logical choice, valid finish, final automatic [usage](https://openrouter.ai/docs/cookbook/administration/usage-accounting)
with token counts within bounds, explicit zero cost, is_byok false, clean
SSE termination and body closure. Accept a usage-only frame with empty
choices. Reject conflicting metadata, error frames or incomplete evidence.

For text forward validated content incrementally. Compare monotonic timestamps
of the CLI's first nonempty TextDelta and upstream finish observed at ingress
before any withholding. Require multiple genuine content frames and a delta
strictly before finish on turn one. Compare joined deltas with committed text.
Never split or delay frames to manufacture proof. Keep deltas provisional
until accounting and closure pass. Buffer lookup responses through validation
before exposing calls. Buffered lookup cannot prove streaming.

Report only approved identities, hashes, local ordinals, timings, counts,
known tool names, token usage, cost and outcome codes. Suppress headers,
raw errors, traces, arguments, prompts and bodies. Keep SQLite private.
Separate refusals and invalid model proposals from unsupported provider
features, adapter conversion differences and broken runner invariants after
valid input. Reproduce defects offline, fix and review before any new approval.

## Offline review gate and deferred work

Exercise the packaged path with mocks. Check exact outgoing limits and
routing, unauthenticated catalog, blocked unsafe sends, withheld finish,
usage-only SSE, missing cost, wrong identity, duplicate or mismatched calls
and results, transport attempt ceilings across restarts, cancellation,
body disposal and redaction. Require no follow-on send after any fault.
Run full [CI](../.github/workflows/ci.yml) including package isolation
and the frozen 223-record Pi comparison.

Steering, abort and delegation are later individual decisions. Paid OpenRouter
is disabled pending explicit budget approval. [Ollama Cloud](https://docs.ollama.com/quickstart)
gemma4:31b stays disabled pending separate review of its host-bound secret,
included allowance and protection against paid overflow or automatic top-ups.
Do not assume OpenRouter accounting or zero cost there.
