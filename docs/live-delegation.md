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

For OpenRouter, before each POST, use the authorized HTTPS proxy for an unauthenticated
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

For OpenRouter, record each POST separately at the HTTP boundary. [AgentRunner](../src/AgentFletch/AgentRunner.cs)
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
automatic sequence. For OpenRouter, with a maximum $0.005 per attempt, the combined
ceiling is 20 logical attempts and $0.10. Keep one external cumulative
record across phases. The OpenRouter path supports Phase A only.

| Layer | Independent offline evidence | Maximum live POSTs |
| --- | --- | ---: |
| HTTP and SDK | One dial, reset, framing, identity, price and receipt rejection | 0 |
| A · Ordinary runner and streaming | Withheld finish, timed deltas, terminal event | 1 |
| A · Persistence | Same-thread recall and unchanged SQLite history | 1 |
| A · Model choice and typed tool | Raw proposal vs adapter, one invocation and exact result | 2 |
| B · Pi | Frozen stdio and WebSocket contract, then one real turn per transport | 2 |
| B · Steering and cancellation | Queue ordering, gated abort, settlement and no late effects | 2 |
| C1 · Handoff | Same thread, consecutive runs and ownership return | 3 |
| C2 · Linked | Task and question IDs, authorized answer, correlated result | 5 |
| C3 · Detached | Persisted task ID, automatic parent wake, one receipt and cancellation isolation | 4 |
| D · Files and skills | Disposable edit, skill isolation and revision validation | 6 |
| Search | Separate adapter and process checks | 0 |

Keep timing-sensitive cancellation on deterministic fixtures. Do not repeat
a public search as part of this matrix. There is no provider switch on failure.

## Direct Ollama Phase A · opt-in only

The packaged console also accepts exactly
`--live ollama --model gpt-oss:120b --phase A`. The same runner, ledger,
[stream validator](../samples/Delegation/PhaseStream.cs), SDK and typed
lookup apply. Two prior attempts consumed one reservation each before
acceptance. Retain both ledgers. A separately authorized fresh sequence
streams a new shipment, reopens SQLite for independent same-thread recall,
then uses a fresh thread for a typed lookup and its continuation.
The following rules replace the OpenRouter routing, pricing and accounting
requirements for this command. No search adapter, plugins or server tools.

Before authorizing the exact reviewed build, verify green CI, the account,
the [tool-capable model and context](https://ollama.com/library/gpt-oss),
and the [rate card](https://ollama.com/pricing). Use the
[single-use approval](../samples/Delegation/README.md#phase-a--ordinary-runner-acceptance).
The lifetime operational allowance is $0.15 across six attempts, including
the two prior reservations. The fresh sequence allows four new POSTs at most.
There are no automatic inference retries, fallbacks or later phases.

- Set Model to `gpt-oss:120b`, Slug to `ollama.com`, Provider to `Ollama`,
  MaxUsd to 0.15 and ManagedHostPlaceholder to false. Keep NoApplicableByok
  and NoEnforcedExtras true. Include [Evidence](../samples/Delegation/OllamaPhase.cs)
  with a nonsecret ContextReference, ContextEstimate 131072, PriorReservedUsd
  0.050 for the two consumed attempts, and InputPerMillion, CachedPerMillion and
  OutputPerMillion of 0.15, 0.014 and 0.60 USD.
- Limit final request JSON to 4096 bytes. Set
  [max_completion_tokens](https://docs.ollama.com/api/openai-chat-completions)
  to 512 including reasoning. Using the entire advertised 128K context as
  input plus completion gives an illustrative estimate of
  (131072 × 0.15 + 512 × 0.60) / 1000000 = $0.019968 per request.
  Reserve $0.025 before each of at most four further logical POSTs. Neither the
  estimate nor the reservation enforces a provider billing cap. Stop on
  reported input over 30000 tokens as unexpected for the synthetic prompts.
- Remove provider variables from every build and test process. Only the
  trusted live process receives OLLAMA_API_KEY. Only its terminal handler
  attaches the bearer to exact HTTPS URLs on ollama.com via the approved
  proxy. The SDK uses a dummy value. Check GET /api/tags before each POST
  to /v1/chat/completions. Keep TLS verification and disable redirects and
  retries. The catalog confirms presence only. Rates require separate review.
- The [24-hour report](https://docs.ollama.com/api/cloud-usage) uses UTC
  hours plus the current partial hour. Start before minute 50. Keep a
  nine-minute overall deadline and a 45-second limit per inference.
  Reject a changed window start. Never replay on rollover.
- Check raw SSE and adapter receipts, then streaming timing, response
  content and committed SQLite history before reconciling each completed
  turn. Report those checks as partial evidence until accounting passes.
  On the intermediate proposal, verify raw and adapted arguments and
  reconcile before allowing tool execution. No further POST can proceed
  with an outstanding reservation.
- Take one baseline pair of personal, model-grouped usage and
  [balance](https://docs.ollama.com/api/balance) GETs. After each POST,
  compare against the last settled snapshot. If either meter is unchanged,
  allow up to four pairs including the initial check within 60 seconds
  (at most 34 account GETs for Phase A). The live process waits at least
  6.25 seconds after each successful account GET before the next one,
  including between turns. The [ten requests per minute limit](https://docs.ollama.com/api/cloud-usage)
  is shared across keys and devices. Leave a quiet minute before starting
  and avoid concurrent polling. GET failures stop immediately and report
  only the operation, numeric status (0 if unavailable) and category.
  A 429 ends the run without another request. Do not advance the baseline during lag. Reject regressions,
  unexpected activity, changed nonzero observations and invalid counters.
  Require zero included allowance and sufficient purchased funds. Match raw
  SSE and SDK token totals for each response. Require the same window start,
  one matching model and aggregate request delta and cached subset.
  Require positive matching usage and purchased-credit deltas. Allow a
  decimal difference of at most $0.00001 from the token estimate. This is
  an empirical tolerance for a difference of two displayed snapshots.
  With nearest rounding, two half-increment errors could add to one
  increment. The APIs specify no rounding mode or precision guarantee.
  The original 101 input (48 cached) and 275 output tokens yield an
  estimate of $0.000173622 against a reported $0.00018. The cause of that
  difference is unknown. These account correlations cannot establish
  individual charges. Persistent lag, larger discrepancies, other activity, malformed
  receipts and uncertain results stop the sequence.
  Do not retry. Retain the consumed ledger for review.

The offline `--phase-a-test` uses synthetic account responses, a loopback
peer and dummy credentials through this same package path. It also retains
the separate SDK compatibility probe. No fixture grants live authorization.

## Direct Ollama C1 · same-thread handoff

Build the isolated consumer with `python3 scripts/delegation.py` and run
the printed DLL with `--phase-c1-test` offline. For a separately reviewed
live run use `--live ollama --model gpt-oss:120b --phase C1` and a fresh
private `~/.agentfletch-phase-c1` approval bound to that build. Use the
Ollama controls above with Handoff true, TerminalBuild absent, prior
reservation zero for this phase and MaxUsd 0.075. Reserve $0.025 per
request, with three requests maximum. This is an operational allowance.
The same account reconciliation and stop rules apply.

The lead must pass a random pickup ticket and the 12 kg parcel weight to a
reviewer who checks the 15 kg limit. Only the reviewer starts with the approval
code. Check both outbound nested schemas, model-selected calls and five-field briefs
(up to 768 UTF-8 bytes each), zero shared history, and the final lead
answer containing both values. Reopen SQLite and correlate three completed
runs, both switches and invocation results on the original thread. Keep
queue races in the deterministic HandoffTests, including
PendingHumanInputBlocksPublicationUnlessCleared.

For a separately approved, single-proposal diagnostic use `--phase C1-probe`
with a private `~/.agentfletch-c1-probe` approval, Handoff and Diagnostic
true, MaxUsd 0.025. This mode stops with a nonzero exit even for a valid
proposal. It buffers the response and withholds it from the SDK to prevent
dispatch. A valid probe reconciles before stopping. If validation stops
before a receipt, inspect settled account deltas separately without replay.
The c1-v1 diagnostic reports fixed validation categories and whether the
failed run showed zero dispatch after SQLite reopen. A passed proposal
alone cannot establish C1 acceptance.

## Direct Ollama C2 · linked clarification

Run the isolated driver with `--phase-c2-test` offline. For a separately
reviewed run, use `--live ollama --model gpt-oss:120b --phase C2` and a
fresh private `~/.agentfletch-phase-c2` approval for that build. Set Linked
true, leave Handoff and Diagnostic false and omit TerminalBuild. Reserve
$0.025 per POST, with zero prior reservation for this phase and MaxUsd
0.125. Start before minute 45 UTC. The driver rejects any request above
4096 bytes and keeps the existing completion and reconciliation limits.

The parent delegates a booked parcel without sharing history. The reviewer
needs the bay code held by the parent. Only the child knows the seal. Check
the assignment, one question and its addressed answer, the child's label
and the parent's final reply. Reattach the linked root after each run.
Replaying all four settled deliveries must produce no events or new runs.
Keep queue ordering and cancellation in deterministic LinkedTests.

## Direct Ollama C3 · detached worker and automatic wake

Use `--phase-c3-test` offline. For a separately reviewed run use
`--live ollama --model gpt-oss:120b --phase C3` and a fresh private
`~/.agentfletch-phase-c3` approval for the exact build. Set Detached true,
omit TerminalBuild and leave the other phase flags false. Use zero prior
reservation for this phase and MaxUsd 0.10. Start before minute 45 UTC.
Reserve $0.025 per POST for at most four requests. Keep the 4096-byte
and 1536-token completion limits and reconcile each response before advancing.
C3 and D use the higher completion limit, including reasoning. At $0.15/M
input and $0.60/M output, 131072 input plus 1536 output tokens would cost
$0.0205824 per request. This estimate does not guarantee a billing cap.
The driver reports normalized finish categories and rejects incomplete
arguments even when the provider signals tool calls.

A single worker admits a detached review. Hold the child before its
model call until the parent returns a pending status on a second prompt.
Release the child to calculate spare capacity and issue a sealed label.
The worker delivers the result to the idle parent automatically. Verify
the completed start and result receipts after SQLite reopen. Replay only
those settled delivery IDs and confirm unchanged run histories. Test task
cancellation, parent abort and scheduling races with deterministic workers.

## Direct Ollama D · Linux filesystem and skill

Run the isolated consumer with `--phase-d-test` offline. This runs real
native tools against disposable files with synthetic streaming responses.
Phase D and skill authoring share the same stream checks. On failure,
`stage` gives the broad phase and `stream` identifies the active check.
`finish` classifies the terminal reason seen so far. Missing means no
reason was recorded. Unknown never prints the supplied value. A rejected
proposal at `Contract` also reports the local rule in `check`. Stop after
a failure even if the account meter is unchanged.

[Ollama compatibility](https://docs.ollama.com/api/openai-compatibility)
covers streaming chat and tools. The sample accepts a stricter subset.
For example, the [public middleware](https://github.com/ollama/ollama/blob/main/middleware/openai.go)
can attach timings to a final usage chunk. The fixture verifies that
`TimingsExtension` still stops before dispatch. This is a compatibility
case to investigate only if observed on the approved route.

Use `--live ollama --model gpt-oss:120b --phase D` only with an independent
review of the exact build and a fresh private `~/.agentfletch-phase-d`
approval. Set Files true, leave the other phase flags false, omit
TerminalBuild and use zero prior reservation for each independent task.
The approval selects the task. Use a fresh single-use approval and clean
home for each invocation. The same command runs all tasks individually.

| FileTask | Exposed native tools | Maximum POSTs | MaxUsd |
| --- | --- | ---: | ---: |
| `glob` | glob | 2 | 0.050 |
| `grep` | grep | 2 | 0.050 |
| `read_file` | read_file | 2 | 0.050 |
| `edit_file` | read_file, edit_file | 3 | 0.075 |
| `write_file` | write_file | 2 | 0.050 |
| omitted or null | full workflow | 8 | 0.200 |
| `integrated` | all five tools once, GPT-OSS only | 6 | 0.150 |

The integrated test has a 5,447-byte ceiling per serialized request.
It asks the model to inventory Markdown files, find the marker, read
the matching file, apply the skill convention and create a separate note.
Only the skill supplies the command. Five tool turns leave one response
for the report. The host checks both discovery receipts, the revision,
the edit and create effects, and all five invocations after SQLite reopen.
Oversized history stops before transmission. No messages are dropped.

The brief names the declared grep arguments (root, text and optional
pattern). An extra field stops this paid sample at proposal validation,
before dispatch or another request. The ordinary AgentRunner can continue
within its limits. For example, a grep call with an undeclared path consumes
one tool call, records a rejected invocation without starting the tool and
returns a matching error result with the text `Tool request rejected.` to
the next model turn. The filesystem tool never runs or returns a search
result in that case. See `UndeclaredGrepFieldRejectsBeforeDispatchAndReturnsMatchedError`
in [ToolLoopTests](../tests/AgentFletch.UnitTests/ToolLoopTests.cs).

Each staged task checks the actual invocation, result, final answer,
reopened store and complete directory. Discovery and read tasks receive
a read-only grant and no skill. The read challenge uses a random command
known to the model only through the file. The edit and create tasks
receive separate restricted build instructions. No task shares history
or files. A staged pass alone does not establish workflow acceptance.

Reserve $0.025 per POST. Start before minute 40 UTC.
The completion ceiling is 1536 tokens including reasoning. Keep the five
complete declarations and all prior calls and results. The eight-request
fixture reaches 6860 bytes with 40-byte call IDs and two verification reads.
Outside the integrated test, bound each D request to 16 KiB to allow different result sets and argument
lengths. Reject larger bodies before sending without truncation or fallback.

The host creates a private temporary directory with one work grant,
writable only for edit, create and the full workflow. SQLite and the editor's restricted build skill are outside that
grant. Only the skill supplies the randomized replacement convention.
The target is the Markdown document containing the marker. Discovery is
model-selected. A missing or null grep pattern searches the whole grant,
so both that document and the text decoy can appear in the same result.
The model can also browse Markdown files without grep. Check each proposed
tool against its declaration and the granted tree. Require the target
marker and revision from read_file before permitting the exact edit.
The note can be created independently, once, in either order. It must
contain only the skill command without a newline. Native read offset
and limit default when omitted and do not accept null. Edit occurrence
and the create-time revision can be omitted or null. Reject dot segments
as the native path validator does. Check the full edited byte sequence
even when the model includes surrounding text in its replacement.
The final answer must include the command as a distinct token.
Reopen SQLite, correlate every actual tool receipt, and compare all four
files byte for byte including the BOM and line endings before cleanup.
Do not retry uncertain effects. No project or user workspace is granted.

### Kimi coding model for the remaining D checks

Use `--live ollama --model kimi-k2.7-code --phase D` with the same
single-use approval procedure. Verify the exact authenticated catalog
identifier, [model and tool support](https://ollama.com/library/kimi-k2.7-code),
[prices](https://ollama.com/pricing) and settled self-account counters
first. Set Model to `kimi-k2.7-code`, ContextReference to
`https://ollama.com/library/kimi-k2.7-code`, ContextEstimate to 262144
and InputPerMillion, CachedPerMillion and OutputPerMillion to 0.95, 0.19
and 4.00 respectively. The usage check attributes deltas only to the
approved model and requires all other model groups to remain unchanged.

The Kimi tasks are grep and write_file (two requests each, MaxUsd 0.52
each), the combined workflow (eight requests, MaxUsd 2.08) and the
separate [skill-creator acceptance](../samples/SkillCreator/README.md)
(FileTask skill-creator, two requests, MaxUsd 0.52). This last task
requires a reserved private draft directory, one write_file create and
a final JSON receipt identifying SKILL.md as pending_host_review.
Validation, inspection and registration are separate host decisions.
Run the workflow once only after both independent checks pass. Use a
new workspace and approval every time. Never retry a consumed task.
The operational reservation of $0.26 per request covers the illustrative
full 256K context plus 1536 output tokens at the listed prices. Actual
requests remain limited to 16 KiB. Provider billing can differ from
estimates. Report the measured debit and per-model token deltas separately.

## Browser accounting stops

Each GPT-OSS 120B browser turn below used two requests. The packaged
Phase A regression replays the saved counts offline against the same
decimal estimate and tolerance, even assuming usage equals debit.
This tests the cost comparison only. The single-request Phase A guard
still requires its own matching counters and window for each POST.

| Turn | Proposal input / cached / output | Continuation input / cached / output | Estimate USD | Observed debit USD | Difference USD |
| --- | --- | --- | --- | --- | --- |
| Directory lookup | 182 / 64 / 40 | 217 / 160 / 9 | 0.000058786 | 0.00007 | 0.000011214 |
| Cloud checklist creation | 285 / 64 / 121 | 389 / 224 / 25 | 0.000149532 | 0.00016 | 0.000010468 |

The [rate card](https://ollama.com/pricing) lists $0.15 input, $0.014
cached input and $0.60 output per million tokens. [Cloud usage](https://docs.ollama.com/api/cloud-usage)
includes cached tokens in input. Subtract them once before pricing
uncached input. The [balance](https://docs.ollama.com/api/balance)
reports remaining credits. Neither endpoint documents how individual
charges are rounded. Rounding each estimate upward to $0.00001 before
summing happens to reproduce both debits. Two aggregate snapshots cannot
establish that rule or attribute a cost to each call.

Both differences exceed $0.00001. Keep the stop and the original evidence.
Directory recall and checklist completion after reopening remain unverified
live. Before another paid run, obtain a documented billing rule or itemized
evidence that explains the discrepancy. Verify it offline against both cases
and retain the independent reservation, token, usage and balance checks.
