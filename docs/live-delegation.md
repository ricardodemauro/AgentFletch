# Phase A · Ordinary conversation and one native lookup

Design for [#56](https://github.com/ricardodemauro/AgentFletch/issues/56)
from [6eb97858](https://github.com/ricardodemauro/AgentFletch/commit/6eb97858d914c79a35b91cfad66900eb635011d6).
The initial design passed independent review at 9cbb335. The revised routing
and accounting rules below require independent review before any inference.
See the [single-use approval procedure](../samples/Delegation/README.md#phase-a--ordinary-runner-acceptance).

## One sequential path through the packaged console

Keep mocks for all unit, ordinary integration, regression and CI tests. Reserve
real APIs for final acceptance or separately justified indispensable checks.
After audited restore use [delegation.py](../scripts/delegation.py) as today.
Select exactly one reviewed route for the printed DLL. The free candidate is

```sh
dotnet "<printed-path>/Delegation.dll" --live openrouter-free --model google/gemma-4-31b-it:free --phase A
```

The alternative requires explicit credit approval for this exact build.

```sh
dotnet "<printed-path>/Delegation.dll" --live openrouter-capped --model openai/gpt-oss-120b --phase A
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
logical POST attempts, four endpoint GETs and 2,048 generated tokens (512 per POST).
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

## Route and price evidence

Before each POST, use the authorized HTTPS proxy for an unauthenticated
GET of the exact model's endpoint catalog. Require one unambiguous active
match by tag and returned provider name, advertised tools, tool choice,
max_tokens and capacity. Pin the full slug in provider.only. No fallback,
automatic routing, top-ups or account changes. Reject any missing,
ambiguous or changed pricing. Only an omitted optional request fee may
count as zero under [provider routing](https://openrouter.ai/docs/guides/routing/provider-selection).
A numeric zero discount never reduces a rate.

| Exact catalog | Endpoint and returned name | Context | USD per million input / output | Reservation per POST |
| --- | --- | ---: | ---: | ---: |
| [Gemma 4 31B free](https://openrouter.ai/api/v1/models/google/gemma-4-31b-it:free/endpoints) | google-ai-studio · Google AI Studio | 262144 | 0 / 0 | $0 |
| [GPT-OSS 120B](https://openrouter.ai/api/v1/models/openai/gpt-oss-120b/endpoints) | coreweave/fp4 · CoreWeave | 131072 | 0.03 / 0.17 | $0.005 |

For the paid route, even 131072 input tokens plus 512 output tokens
at the pinned rates total $0.0040192. Reserve $0.005 before each POST
and never recycle the difference. Four attempts reserve at most $0.02.
Input is also bounded by the request byte limit. These are client limits.
The external service can neither be audited nor capped by a local file.
Treat any charge outside the expected accounting as a stop condition.

Use the configured managed proxy with normal TLS verification and only
a domain-scoped network-secret placeholder. A plain runtime variable does
not establish managed substitution. Add authorization only on the fixed
completion POST. No direct route, other destination, redirect or proxy
override. Review the actual account separately. An allowed model or a
successful probe cannot establish [BYOK](https://openrouter.ai/docs/guides/overview/auth/byok)
exclusion or the absence of [enforced plugins](https://openrouter.ai/docs/guides/features/plugins).
The ordinary inference credential is insufficient evidence of administrator
settings. Never request additional credentials. Skip without reliable evidence.

Keep the pinned adapter, SDK ClientRetryPolicy(0), runner retries off
and one HTTP/1.1 connection attempt per logical operation. Count upstream
proxy or provider replay as unobservable. Do not attest to its absence.
The sample handler rejects caller-supplied routing, limits and plugin
options, and rebuilds the final request with max_completion_tokens 512,
require_parameters true, allow_fallbacks false and max_price set to the
table rates with request zero. Explicitly disable web, file-parser,
response-healing and context-compression. No server tools, :online,
external searches or automatic alternative if an option is unsupported.

## Streaming and per-request accounting

Record each POST separately at the HTTP boundary. [AgentRunner](../src/AgentFletch/AgentRunner.cs)
returns the latest response usage. Require exact model and mapped provider,
one logical choice, valid finish, final automatic [usage](https://openrouter.ai/docs/cookbook/administration/usage-accounting)
with token counts within bounds and explicit cost exactly matching the
pinned rates, is_byok false, no server-tool use, clean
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

## Incremental acceptance matrix

Each row starts with individual offline checks. Advance a live increment
only after its predecessor succeeds and the exact change passes independent
review. The following ceilings are a plan, not extra allowances or an
automatic sequence. With a maximum $0.005 per attempt, the combined
ceiling is 20 logical attempts and $0.10. Keep one external cumulative
record across phases. The current executable supports Phase A only.

| Layer | Independent offline evidence | Maximum live POSTs |
| --- | --- | ---: |
| HTTP and SDK | One dial, reset, framing, identity, price and receipt rejection | 0 |
| A · Ordinary runner and streaming | Withheld finish, timed deltas, terminal event | 1 |
| A · Persistence | Same-thread recall and unchanged SQLite history | 1 |
| A · Model choice and typed tool | Raw proposal vs adapter, one invocation and exact result | 2 |
| B · Pi | Frozen stdio and WebSocket contract, then one real turn per transport | 2 |
| B · Steering and cancellation | Queue ordering, gated abort, settlement and no late effects | 2 |
| C · Handoff | Same thread, consecutive runs and ownership return | 3 |
| C · Linked | Task and question IDs, authorized answer, correlated result | 5 |
| C · Detached | Persisted task ID, automatic parent wake, one receipt and cancellation isolation | 4 |
| Files and search | Disposable seven-call edit, skill grants, validation and process cleanup | 0 |

Keep timing-sensitive cancellation on deterministic fixtures. Do not repeat
a public search as part of this matrix. [Ollama Cloud](https://docs.ollama.com/quickstart)
is a separate candidate only after verification of its managed secret,
[plan and credit drawdown](https://ollama.com/pricing), token cap and
metering. There is no provider switch on failure.

## Ollama compatibility probe · offline only

Run `dotnet "<printed-path>/Delegation.dll" --phase-a-test`. The isolated
[Ollama contract](../tests/PackageConsumer/OllamaContract.cs) uses a terminal
in-memory handler with no sockets or environment credentials. It checks
that the pinned ChatClient and IChatClient serialize a plain streaming
request for gemma4:31b with max_completion_tokens 512 and accept usage
without OpenRouter extensions. One synthetic receipt includes cached input.
The test rejects stale usage and an unchanged included balance. This does
not exercise cloud access, tool choice, persistence or a complete live run.

Any future live route needs separate review. Require a private execution
environment and host-scoped HTTP network secret for ollama.com. Do not use
a raw runtime variable. Verify substitution in a fresh instance before
use. Never give credentials to builds, fixtures or children. Allow only
HTTPS via the verified proxy. Preflight the exact model using GET /v1/models.
Use POST /v1/chat/completions only, with no server tools or search. Apply
the same single-use four-attempt ledger and stop rules as Phase A.

For a proposed 8192-byte synthetic request ceiling, conservatively estimate
32768 input tokens including formatting and cap generated tokens at 512
including reasoning. At [published rates](https://ollama.com/pricing) of
$0.14 per million uncached input and $0.40 per million output tokens this
estimates $0.00479232 per call. The input estimate is not a provider cap.
Do not authorize on this estimate alone. Require independent evidence of
bounded tokenization and applicable rates before reserving $0.005 per call.

Compare one baseline and each post-call snapshot of personal
[usage](https://docs.ollama.com/api/cloud-usage) and
[balance](https://docs.ollama.com/api/balance) in the same reporting window.
Use scope=self and group_by=model. Require exactly one attributable request
and reconcile its token counts, cached portion at $0.05 per million and
usage_usd with the included-balance drop. Purchased credits must remain
unchanged. Usage value does not establish a cash debit. Stop before another
POST on missing or delayed reporting, shared or legacy balances, possible
auto-reload, competing activity, window changes or discrepancies.
