# Opt-in live model acceptance through the Delegation console

Draft for [#56](https://github.com/ricardodemauro/AgentFletch/issues/56).
Baseline [6eb97858d914c79a35b91cfad66900eb635011d6](https://github.com/ricardodemauro/AgentFletch/actions/runs/52029255693).
This is a proposal. The commands with live flags do not exist yet. No live
acceptance is claimed. The prior single-tool provider probe establishes
feasibility only. The question here is whether an actual model can use the
packaged runtime to accomplish work across ownership and delivery boundaries.

## What needs a real model

Use mocks for **all** unit tests, ordinary integration, regression and CI.
Keep deterministic race schedules, crashes, recovery, replay, access denial,
malformed streams and spending guard tests offline. Reserve live APIs for
final integration or a separately justified indispensable check. A previous
one-call tool probe cannot establish multi-turn competence.

Start with [OpenRouter Gemma 4 31B free](https://openrouter.ai/google/gemma-4-31b-it:free)
for its advertised native function calling or explicitly select
[Ollama Gemma 4 31B](https://ollama.com/library/gemma4:31b) for cloud acceptance.
For separately authorized paid work, consider
[google/gemini-2.5-flash](https://openrouter.ai/google/gemini-2.5-flash)
based on [Google's function calling support](https://ai.google.dev/gemini-api/docs/models/gemini-2.5-flash).
Recheck availability and capability before use. Skip unsupported candidates
without substituting a smaller model. Compare models only on explicit request.

## Entry point and isolation

Keep [the existing console](../samples/Delegation/README.md), its loopback
default, both Python test commands and CI deterministic even with a secret
configured. After the documented audited restore, use
`python3 scripts/delegation.py` to prepare the external consumer. Proposed
first invocation, with a candidate subject to fresh checks:

```sh
dotnet "<printed-path>/Delegation.dll" --live openrouter-free --model google/gemma-4-31b-it:free --case conversation
```

Require all three options exactly once and a known case. Reject mixed modes,
reopen, audit, endpoint overrides and extra arguments before network access.
No environment-triggered live mode. A future opt-in Python driver starts that
same DLL, sends only fixed synthetic user inputs over stdin, waits for typed
status signals and checks the exit and final evidence. Keep decision-making
inside the normal console and runner. No direct completion probes. One case
per private fresh session. Restrict live input to approved task prompts,
clarifications and local controls. Never forward arbitrary operator text,
paths, credentials, old transcripts or production data.

- Extend the explicit source manifest in [prepare](../scripts/delegation.py)
  with reviewed sample files only. Preserve [pack and build checks](../scripts/verify-packages.py),
  local feed, commit and hashes, cold cache, compile item and byte checks,
  exact package assets and license audit. Consume AgentFletch, Storage.Sqlite
  and Workers at 1.0.0-local.16 with Microsoft.Extensions.AI.OpenAI 10.11.1
  and OpenAI 2.14.0. Keep the fixture shared framework, AI abstractions
  10.11.1 and SQLite provider 10.0.16. No new references, project links,
  library source copies, dependency changes or provider code in packages.
- Branch at [Program.cs](../samples/Delegation/Program.cs) composition before
  starting ChatServer. For ordinary cases use one new AgentRunner(store)
  as in [Standalone](../samples/Standalone/Program.cs) with SQLite, one
  definition, no delegation routes, control tools, pump or worker. Only
  for later delegation cases reuse one AgentRunner.CreateDelegating, the shared
  IChatClient, lead and reviewer definitions, explicit routes, SQLite,
  StreamAsync consumption, host pump and DelegationWorker. Keep handoff
  roots separate. Use public store reads, events and task receipts. No
  second execution loop, private hooks, SQL edits or Pi changes.
- Register only read-only typed C# tools alongside the applicable built-in
  controls. Reuse the Query lookup with audit off, exclude mark, and add a
  small ITool with a typed numeric record ID and in-memory synthetic result
  containing a fresh reference code. Reject out-of-range input. Count native
  executions independently. Restrict reviewer records to the reviewer.
  Give the lead a separate harmless directory lookup for lookup and steering.
  No file, shell, network or provider-hosted tool access. Treat all generated
  text and task data as untrusted. Never execute a reply as console input.

## Select one provider policy per process

The only default is the fixture. The standard live example selects
`openrouter-free`. The other proposed live invocation is
`dotnet "<printed-path>/Delegation.dll" --live ollama-cloud --model gemma4:31b --case conversation`.
Select an immutable sample policy by this closed list before constructing
the shared adapter. Bind one host, proxy placeholder, request allowlist
and response validator. Do not load the other provider's credentials.
No dynamic URLs, cross-provider retries, automatic comparisons or fallback.
Both use the same prompts, role grants, public API calls and case assertions.

The common transport rules are managed proxy only, exact destination,
zero retries, capped JSON and SSE, exact returned model, clean completion,
incremental validation before tool execution and the shared budget below. Each
policy independently constrains wire fields and accounting. No new SDK.

### OpenRouter free

The spend budget is **$0**. All conditions below are mandatory. A model name,
a successful earlier probe or a balance check alone cannot authorize a call.

1. Require a reviewed, current account configuration with no provider keys
   (including shared or fallback keys), paid defaults, plugins, presets,
   web search or routing overrides. [BYOK can take priority](https://openrouter.ai/docs/guides/overview/auth/byok).
   Require operator evidence tied to this proxy account before enabling a run.
   If that cannot be established, skip. Never inspect the real key or call
   key endpoints. Use only the managed network-secret placeholder for
   OPENROUTER_API_KEY via the configured HTTPS proxy. No real credential
   argument, file, prompt, environment dump or direct connection. Require
   verified managed proxy routing with direct egress denied, no bypass,
   no proxy retries, normal TLS checks and redirects disabled. Fail closed
   if these guarantees are unavailable.
2. Before each completion, in the same serialized critical section, fetch
   only the public [models catalog](https://openrouter.ai/docs/guides/overview/models)
   at GET https://openrouter.ai/api/v1/models without app authorization.
   Require a unique exact concrete vendor/model:free ID, no router or extra
   variant, text input/output, tools in supported_parameters and adequate
   context. Require explicit zero prompt and completion prices. Parse
   invariant exact zero without floating-point rounding or underflow.
   Reject malformed, duplicate, negative, unknown or nonzero price entries.
   An omitted optional request fee alone may be treated as zero under the
   [routing contract](https://openrouter.ai/docs/guides/routing/provider-selection).
   No stale cache, model discovery fallback or automatic substitution.
3. [Loopback.Adapt](../tests/AgentFletch.ChatFixtureTests/Loopback.cs) demonstrates
   the pinned ChatClient, OpenAIClientOptions.Endpoint, HttpClientPipelineTransport,
   ClientRetryPolicy(0) and AsIChatClient(). Keep Loopback's local-only guard
   intact. OpenAI 2.14.0 net10.0 XML documents ChatCompletionOptions
   MaxOutputTokenCount but no typed provider or max_price member. Build
   a separate sample-only transport using those same seams.
   Do not assume ChatOptions or SDK extensions serialize OpenRouter fields.
   Use a reviewed System.Net.Http DelegatingHandler immediately before the
   proxy-only transport. Reject synchronous sends and any URI except exact
   POST https://openrouter.ai/api/v1/chat/completions, including query,
   userinfo, fragment or alternate port. No cookies, redirects, alternate
   client, SDK retry, runner RetryOnce, driver retry or replay after timeout.
4. Bound and parse final outgoing UTF-8 JSON with System.Text.Json. Reject
   duplicate keys recursively, unknown fields, conflicting options and any
   caller routing settings. Allowlist the pinned wire shape for one selected
   model, text messages, native function schemas and correlated calls/results,
   streaming with usage and one bounded output limit. No models array, auto
   router, plugins, search, transforms, media, BYOK, forced tool choice or
   arbitrary extra headers. Rebuild content with fresh length and exactly
   this top-level routing member, then revalidate the bytes handed off on
   **every** round, including answers, queued turns, workers and wakes.

   ```json
   {"provider":{"max_price":{"prompt":0,"completion":0,"request":0},"allow_fallbacks":false,"require_parameters":true}}
   ```

5. [AgentRunner](../src/AgentFletch/AgentRunner.cs) consumes streaming updates.
   Wrap the response stream with a bounded incremental SSE validator.
   Validate status, framing, consistent exact actual model and one choice.
   For text-only runs reject tool fragments and forward each validated
   content frame immediately. Hold finish and stream termination until
   final [usage](https://openrouter.ai/docs/cookbook/administration/usage-accounting),
   zero cost, is_byok false and clean termination are verified. Never
   synthesize chunks. Treat early deltas as provisional. Fail the stream
   on error frames, conflicting metadata, nonzero charges, missing proof
   or aliases. Independently latch failure if the adapter stops reading.
   For tool-enabled runs buffer the bounded response until validation,
   then pass original bytes once. This trades tool-turn latency for
   accounting checks before any tool effect. Test both paths offline.
   Post-response checks detect violations and cannot reverse a charge.
   If routing controls or provider accounting cannot be trusted, do not run.

### Ollama Cloud within an existing allowance

Use the [direct cloud API](https://docs.ollama.com/quickstart) at
https://ollama.com/v1 through the normal managed HTTPS proxy. Require
the host-scoped OLLAMA_API_KEY HTTP network-secret placeholder. Never read
the real key. Permit only POST https://ollama.com/v1/chat/completions.
No local daemon, OpenRouter intermediary, hosted search, other endpoint,
external tool or extra routing field. Require an explicit available cloud
model with documented tool, context and streaming support. Check the
[compatible request fields](https://docs.ollama.com/api/openai-compatibility)
against the actual adapter output. Use only max_completion_tokens capped
at 512 including reasoning, stream and usage reporting, with the shared
text and function allowlist. Reject a second limit or OpenRouter fields.

Before sending, require operator verification of the current plan, remaining
included allowance, model rates, shared usage and a hard stop before paid
overflow. [Ollama pricing](https://ollama.com/pricing) describes possible
drawdown of purchased credits after included usage. Disable automatic
top-ups and require no accessible paid overflow, pay-as-you-go or upgrades.
Reserve a conservative upper bound against included usage per request
using the full model context and output cap. Respect any tighter plan
limits. Skip if coverage or isolation cannot be verified. Stop on quota
or rate responses without retrying. No assumption of zero charge.

Validate returned usage against the reservation and record token counts.
Do not send provider.max_price or require OpenRouter cost or is_byok
fields. Mark unavailable monetary data unknown. Require proof of quota
safety independently. Missing required metering stops the campaign.

### Paid OpenRouter is disabled

A balance or earlier successful call grants no spending permission. No
paid CLI selection in the initial implementation. A future distinct
policy requires separate explicit authorization for an exact model,
expiration, maximum USD per call and aggregate USD ceiling. A future `--live openrouter-paid` must
also bind both caps to the authorization and approved case list. Check
fresh pricing and enforce numeric provider.max_price prompt, completion
and request ceilings on every POST with allow_fallbacks false and
require_parameters true. Reject unknown fees or a reservation exceeding
either remaining limit, even by rounding. CLI flags alone cannot authorize
a charge. Never relax
the free validator. Require enforceable account spending limits, reviewed
rate ceilings for every billable dimension and atomic worst-case reservation
before each POST (full context, generated tokens, fees and rounding).
Reconcile actual charges before proceeding. Retain ambiguous reservations
and stop on any uncertainty. No BYOK, top-ups, plugins or fallback.

## Run budget and evidence

### Phase A · Ordinary conversation first

Implement and independently review only this phase first. Launch
`conversation` with zero tools. Use CreateThreadAsync and consume
StreamAsync through the actual packaged CLI for both turns.

1. Ask for a short plain-text description of a fictional shipment with a
   fresh random tracking reference. Require nonempty relevant text and
   multiple genuine provider content frames with a TextDelta observed
   before upstream completion. Compare concatenated deltas to committed
   assistant text. Record event order and timing, never raw content. A
   single buffered response cannot prove streaming.
2. After settlement ask for the reference again without including its
   value. Verify the original user datum in the SQLite snapshot and
   outbound history, absent from the new prompt and instructions. Require
   correct recall on the same thread with a distinct run ID.
3. Only then launch `lookup` on a fresh ordinary thread with one typed
   directory tool. Generate the unpredictable code inside native execution.
   Check the requested numeric ID, one invocation, matching call and result
   IDs and value in stored and outbound messages, then the same code in
   the final response. No other tools or prefilled result.

For every turn require one RunStarted and one RunEnded with the same
unique run ID, expected thread, Completed status, matching persisted
history after settlement and no active run. Check earlier turns remain
unchanged. Stop on the first failure, skip or inconclusive observation.
Diagnose it, reproduce defects with mocks, fix and review the regression,
then repeat the affected gate under a fresh authorization before advancing.
Do not modify prompts to force a pass or treat provider outages as code bugs.

### Phase B · One increment at a time

Only after Phase A passes on the selected build and model, test steering
then abort on the ordinary runner. Add linked review, continuation,
handoff and detached work individually in table order after separate
review of each increment. No batch launch or automatic next case.
Carry forward the same stop rule. The following ceilings include Phase A.

 Each proposed stage below is a ceiling on completion
POST attempts. Reserve before dispatch, including failures. Allow at most
one OpenRouter catalog GET per attempt, no parallel network calls, one worker consumer,
one child at a time, two ownership switches and eight tool calls per case.
Use one shared stop latch across all destinations and an aggregate driver
ledger across processes. Cap each request at 32 KiB of JSON and 512 generated
tokens using the verified supported wire field. Limit context by runner byte
budget and catalog context, check reported counts after each turn. Bound
catalog to 16 MiB and SSE to 256 KiB. Allow 10 seconds per GET, 45 seconds
per POST including body, 3 minutes per case and 12 minutes overall.
Across selected providers combined, the campaign ceiling is 27 POSTs, 27 GETs and 13,824 generated tokens.
Input bytes bound payload size, not exact billed tokens. No unattended
restarts, retries, model comparison or replenishment of exhausted budgets.

Use ordinary role descriptions and user goals. No Scenario.Route, fixture
gates, canned assistant messages, injected calls, prescribed argument JSON
or exact prose matching. Check IDs privately across outbound history,
events, native invocations and committed snapshots. A fluent answer without
the corresponding work cannot pass.

| Case | POST cap | User goal and required evidence |
| --- | ---: | --- |
| A · conversation | 2 | One POST per turn. Confirm streaming before recall. |
| A · lookup | 2 | Find the directory reference for entry 7. Verify one native lookup, paired call/result in the next request and the fresh code in the answer. Stop the campaign unless this passes. |
| steer | 2 | During an active directory query submit a concise formatting correction via a new local steer command using EnqueueAsync with QueuedInputKind.Steering. Verify committed acceptance and single inclusion at the next eligible boundary, paired tool history and corrected answer. Existing queue means FollowUp. |
| B · abort | 1 | During a real ordinary text request use abort to cancel the active StreamAsync token. Verify cancellation settlement, no further dispatch, late effects or active run. Reserve AbortLinkedAsync and paused-tree checks for delegation roots. |
| linked | 7 | Ask the lead to retain ownership and have a reviewer verify the destination country, leaving the city unspecified. Wait for an actual child question relayed by the lead, then supply Lima through the lead. Verify matching task and question IDs, one authorized answer, resumed child lookup, Peru outcome and one settled result receipt at the parent. |
| continue | 5 | Request a review and an independent checklist while waiting. Verify a true continuation, one ContinueParent receipt before result delivery, useful parent progress and later correlated result. Record actual timing separately. |
| transfer | 4 | Ask the reviewer to take ownership, verify a record and return the finding to the lead. Require lead → reviewer → lead on one handoff thread, distinct sequential runs, reviewer lookup and matching final reference. |
| detach | 4 | Request background verification and later notification. Require a detached ID, initial parent settlement, worker result, one automatic receiving run on the same parent and one spent receipt with the finding. No manual wake or extra prompt. |

### How to drive and judge the CLI

For each approved case launch the prepared DLL with the selected provider, model and
case. Wait for Ready, send the approved natural-language goal, consume
events concurrently and use status until the relevant transition. For
transfer use the handoff target. For linked and continue observe the host
pump and submit any clarification only through the human root. For detach
wait through the worker wake without prompting again. In each successful
review require the actual lookup result to reach the lead, one terminal
outcome, matching run and thread identities and no orphan active work.
For continue require a concrete independent checklist before the result
receipt. For steer request a one-line response containing the reference
and check the line count. After successful settlement send join, status and quit.
Verify a clean exit and no unresolved worker IDs.

As a separately reviewed follow-up within the remaining allocation after detach, start a background review, observe its real task ID, send
`cancel TASK` while active and verify CancelDetachedAsync acceptance,
terminal cancellation, no success delivery and an unaffected parent.
Use a local ID alias mapped by the console. Do not manufacture latency.
Never proceed after uncertain accounting. Keep exact race coverage
in the fixture.

A missed timing window is inconclusive. An in-flight cancellation may lose
usage evidence. Count the attempt, record unknown cost and stop even if the
local abort succeeded. Resolve accounting before any later stage. On any safety fault close dispatch
before releasing the network permit, cancel pending work, join streams and
worker, check unresolved runs and preserve private state for review if needed.
Never resume automatically. Remove disposable data after reconciliation.

Emit only provider mode, case, SHA and package hashes, approved model ID and match flag,
local correlation ordinals, counts, elapsed time, known tool names and
outcome codes, reported token totals and cost when available. Mark absent
values unknown. Suppress raw exceptions, tracing, headers, bodies, prompts,
tool arguments, provider IDs and unrestricted status or audit output.
Keep synthetic SQLite state private. Report each dimension separately.

- Pass requires verified protocol, user outcome and safety evidence.
- Skip unavailable free capacity, unsupported parameters or rate limits.
  Stop on credit errors, price changes, ambiguous transport, exhaustion or
  incomplete evidence. Flag unexpected charges or policy violations as
  safety failures. Never count a skip as acceptance.
- A refusal, wrong tool, invented answer or missed delegation is model
  evidence. Record invalid argument schema or an unknown tool as a model
  proposal failure only after confirming the advertised schema and raw
  structured response agree with the adapter projection. Check rejection
  caused zero native effects. Rejected supported parameters, missing tool
  streaming or incompatible framing require provider capability review.
  If a valid wire call disappears or changes in conversion, isolate the
  pinned adapter with a synthetic stream. A valid accepted action with broken ownership, pairing, queue
  or receipt invariants is a framework suspect. Isolate adapter failures
  separately and reproduce with synthetic offline fixtures before attribution.

## Approval and regression gates

Independent review of this exact design head must precede coding. Review
the implementation independently again before any live execution, including
account and proxy prerequisites, byte-level evidence and stop behavior.
Owner or authorized reviewer approval and green exact-head CI remain
separate gates. Keep #56 open for later implementation and results.

Verify partial text arrives while the mock withholds finish and that late
accounting failures prevent success or a second turn. Drive the actual packaged CLI offline through a recording fake terminal
handler with synthetic SSE. Capture final bytes for each destination.
Prove zero sends on invalid selection, missing proxy, price or schema drift,
duplicate fields, unsupported tools, routing injection and exhausted limits.
Exercise redirects, 402, 429, 5xx, partial streams, cancellation, model
mismatch, missing required accounting, BYOK, wrong host or secret scope,
Ollama paid spillover, unavailable quota, disabled paid selection and competing worker sends. Assert no retry,
no unvalidated tool execution, no subsequent send and no sentinel secret
or header in output. Keep fake transport inaccessible from live arguments.
Run the full [CI workflow](../.github/workflows/ci.yml), including the
package gate and frozen 223-record Pi comparison, without live credentials.
