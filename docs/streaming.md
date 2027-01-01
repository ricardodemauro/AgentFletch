# Streaming runs

Supply a streaming `IChatClient` and reuse a store across turns. The caller owns
the client and must support concurrent calls when sharing it across threads.

```csharp
var runner = new AgentRunner(new InMemoryAgentStore());
var agent = new AgentDefinition("assistant", "Reply briefly.", client);
var thread = await runner.CreateThreadAsync(agent.Id, token);

await foreach (var item in runner.StreamAsync(agent, thread.Id, "Hello", token))
{
    if (item is TextDelta delta) Console.Write(delta.Text);
    if (item is RunEnded end) Console.WriteLine(end.Result.Run.Status);
}
var next = await runner.RunAsync(agent, thread.Id, "Continue", token);
```

Each enumeration accepts a new run on first read. The store commits the input
and acquires the thread lease before `RunStarted`. A busy thread or mismatched
agent fails before dispatch. Each model round receives the optional system instructions, selected history,
new input and committed output of the current run once.
The same execution loop drives both public entry points.

`TextDelta` is provisional. A final reply requires nonempty assistant text with an explicit
`ChatFinishReason.Stop` and clean stream completion.
Replace displayed deltas with that committed message. Missing or invalid finish,
unsupported content and provider errors produce `RunError` with a sanitized
failure kind. Reasoning blocks are ignored. Each run has one terminal event,
`RunEnded`, after the [store commit](in-memory-store.md). A failing store write
throws because the runner cannot claim a committed outcome.

`RunAsync` consumes the same stream and returns the last run’s terminal result. Its
`Messages` contain only this run's committed output. Optional `Usage` keeps the
last provider-reported cumulative value for each token count in the most recent model call.
A new provisional assistant starts without usage, even if middleware denies
dispatch. Missing counts remain null. Usage is returned to the caller only.

## Explicit tool rounds

Pass caller-owned `ITool<TInput,TOutput>` instances in `AgentDefinition.tools`.
The optional `allowTool` predicate receives the validated proposal and its
thread, run and call IDs. Returning false or throwing denies that invocation.
Only cached declarations go into model options. Supply a client without
automatic invocation. There are no built-in tools.

The runner waits for complete `FunctionCallContent`, a tool finish and clean
stream disposal. It records the assistant message with ordered text and call
blocks before processing calls sequentially. IDs are case-sensitive and unique
within the run. Blank IDs, control characters, IDs over 1,024 UTF-16 units and
repeated IDs fail the response. A malformed or unfinished batch executes
nothing. For usable unique IDs observed before failure, `ToolRejected` events
and `RunResult.Rejections` identify the rejected proposals without inventing
arguments or adding incomplete messages to history.

When snapshotting model arguments, the runner checks raw string values and
dictionary keys for unpaired UTF-16 surrogates before the JSON writer can
replace them with U+FFFD. The check includes nested values, characters and
JSON nodes. A malformed input fails the batch before checkpoint or dispatch.
Literal U+FFFD and valid surrogate pairs remain distinct. Middleware supplies
a JSON element. The typed binder rejects unpaired surrogate escapes in a
rewrite before dispatch. Adapters and middleware must validate their own
raw strings before any lossy conversion. Once a caller has replaced a
surrogate, the framework cannot distinguish it from a genuine U+FFFD.

Tool validation checks both the supplied JSON and the effective typed values
after binding, including constructor defaults, initializers and nested collection
entries. The same checks apply after a middleware rewrite. `Required` rejects
missing and null members, and rejects blank strings unless `AllowEmptyStrings`
is set. `StringLength` checks UTF-16 units and numeric `Range` checks both
bounds. Both supplied and bound `float` and `double` values must be finite.
Overridden properties inherit validation attributes according to .NET
`AttributeUsage`. An explicit replacement on the override takes precedence
for a single-use attribute. Constructor parameter rules also apply. Unsupported
validation attributes, including custom subclasses of these built-in rules,
fail registration.
Optional nullable members can remain null. Input members subject to
bound checks need readable values.

Each accepted proposal consumes one of `MaxToolCalls` (default 12), even if
unknown, invalid or denied. These receive a matched error message without
execution events. An over-budget batch fails as a unit.

The runner publishes `ToolStarted` with the original ID and name after the
executing checkpoint and before calling the tool. It checks cancellation again
immediately before dispatch. A start event alone cannot prove tool entry or
an external effect. If cancellation crosses this boundary, the runner keeps
the lease through settlement and records an uncertain error. `ToolEnded`
carries the same ID, committed result text and error flag after the result
checkpoint. Each committed tool message appears in `MessageEnded`.
The next model request
includes the original IDs and JSON results or sanitized errors. `MaxModelCalls`
(default 8) counts every request including the final reply.

If an invocation or output conversion throws, effects may have occurred.
The runner records an uncertain error, rejects remaining calls and stops
with `Interrupted`. Caller cancellation and deadline retain their respective
terminal statuses. Neither implies rollback. The lease stays held until
the tool settles, including during early disposal. No call is retried.

## Text limits

Configure each agent with, for example,
`limits: new RunLimits(maxInputChars: 65_536, maxResponseChars: 262_144)`.
These defaults count UTF-16 code units (`string.Length`), so a supplementary
character such as 😀 uses two units even across split deltas. Both limits
must be positive and include the exact boundary. The runner counts each raw
unit on arrival and holds a trailing high surrogate until the next text fragment
in that block. Only complete Unicode scalars reach `TextDelta`. An unpaired
surrogate, including one at a tool-call boundary or end of response, fails the
model response before any assistant checkpoint or tool dispatch for that turn.

An oversized user input throws `ArgumentOutOfRangeException` before store
access or model dispatch. The response budget applies cumulatively across model rounds. A delta
that would exceed it is neither appended nor emitted. The runner awaits
provider disposal and fails with `RunFailure.Limit` without retrying or
committing provisional text. These per-turn limits exclude system instructions
and stored history.

## Model context

`RunLimits.MaxContextBytes` defaults to 1,048,576 UTF-8 payload bytes per
request. Count the configured instructions once, all message text, each call
ID, name and raw argument JSON, each result ID and result text, and each
registered tool’s name, description and raw JSON schema. Exclude role labels,
provider framing, unprojected details and internal metadata. This is a
deterministic application limit, independent of the provider’s token count.

Reserve instructions, tool declarations and the entire current run first,
including all accepted user inputs and complete calls and results. If they
exceed the budget, the run fails with `RunFailure.ContextLimit` before that
dispatch. Add recent historical runs newest first until the first one that
doesn’t fit. Send selected messages in chronological order. Omit audit-only
inputs as described under middleware. The store still retains full history.

## Steering and follow-up

While consuming a stream, an authorized command handler can submit text after
`RunStarted`. Use one runner per session for independent mode settings and
the same agent definition across writers. Both built-in stores support queues.

```csharp
runner.Modes = new(Steering: QueueMode.All, FollowUp: QueueMode.OneAtATime);
var accepted = await runner.EnqueueAsync(agent, thread.Id,
    QueuedInputKind.Steering, "Use metric units", "c-7", token);
var pending = (await store.ReadAsync(thread.Id, token)).PendingInputs;
```

- Acceptance requires an active thread for this agent. Await the committed
  position before acknowledging. The optional command ID is correlation only
  (up to 256 UTF-16 units). Hosts authorize thread access and deduplicate commands.
  Each input also has a UTF-8 limit of 262,144 bytes. The pending queues together
  default to 64 inputs and 1,048,576 UTF-8 bytes of text plus command IDs.
  Configure `maxInputBytes`, `maxQueuedInputs` and `maxQueueBytes` on `RunLimits`.
  Set `maxQueuedInputs` to zero for single-command agents that cannot accept
  steering or follow-up input. Ordinary prompts still require an idle thread.
- At a completed assistant response or after **all** tool results, the owner
  checks steering before the next round. Each mode defaults to one FIFO item.
  `All` takes every currently pending item of that kind as separate user messages
  in the same model request. Mode changes apply at the next poll on that runner.
  Modes are host settings. Reapply them on restart.
- On a durable delegation root, a pending queue write can delay this check.
  After a tool batch, the owner waits for that write before continuing.
  If proof remains unavailable, the owner settles as `Interrupted` and
  pauses the root. The completed tool results stay paired. Cancellation
  and deadline still apply while waiting. When final text is already ready,
  the owner can complete immediately and leave pending inputs for later.
  Follow [queue reconciliation](sqlite-store.md#lost-write-acknowledgements)
  before draining after an unknown write outcome.
- Each input must pass run and model middleware. A denial blocks the entire
  batch. Run callbacks unwind at run settlement. Model callbacks evaluate the
  latest batch in order, with the last input selecting the client and options.
  The original `Run.Input` remains the first input. Read the transcript for all
  claimed messages. Treat queue snapshots and events as sensitive.
- After successful completion, the same enumeration starts remaining steering
  before follow-up, using fresh serial runs. This includes late steering or
  steering waiting at the final model-call cap. Every run has its own limits.
  `MaxQueuedRuns` bounds queued starts per enumeration (default 64). Inspect
  pending work at that limit. Each claim emits `QueueChanged` and committed
  user messages. Read the store for the latest state after external mutations.
  Consume through stream exhaustion to observe all `RunEnded` events.
- `await runner.ClearQueueAsync(thread.Id, token)` removes and returns only
  pending items of both kinds. To also abort, await clear, then cancel the
  execution token and wait for settlement. Another enqueue or claim can occur
  between those operations. Cancellation never undoes an already claimed input
  or establishes the outcome of an external effect.
- Failure, cancellation or early disposal stops automatic draining. After
  [recovery](sqlite-store.md), inspect pending work. Clear it or explicitly
  enumerate `runner.DrainAsync(agent, thread.Id, token)` on the idle thread.
  Hosts can pass a fourth admission token to cancel the first claim on disconnect. After it commits, the execution token alone governs this run and later claims.
  A fresh prompt cannot jump ahead of pending work. No background reader
  resumes a run or repeats an uncertain invocation.

## Cancellation and disposal

Before acceptance cancellation throws. After acceptance keep reading to see
`Cancelled` or, on deadline, `Failed` with `Timeout`. The deadline starts at
acceptance. Cancellation requests shutdown and cannot undo a settled result.
The runner buffers one event with backpressure while assembling the final text.
Breaking out of `await foreach` disposes the enumerator, requests cancellation
of outstanding work and awaits settlement. Manual consumers must also dispose
the enumerator. To interrupt a pending read, cancel its token and await the
read before disposal.

The thread stays busy until the provider finishes, including async disposal.
If a provider ignores cancellation indefinitely, the pending read or disposal
can wait indefinitely and the lease remains held. Other threads can continue.

## Typed middleware

Supply reusable, concurrency-safe callbacks on the agent. This example takes
two caller-owned streaming clients and a registered tool. Use clients without
automatic tool invocation or provider retries. The application controls which
clients may receive conversation history.

```csharp
static AgentDefinition Create(IChatClient primary, IChatClient alternate, ITool lookup)
{
    var middleware = new AgentMiddleware(
        run: [(context, next, token) =>
        {
            next((outcome, _) =>
            {
                Console.Error.WriteLine($"Run {context.RunId} {outcome}");
                return default;
            });
            return default;
        }],
        model: [(context, next, token) =>
        {
            next(client: context.Run.Input.StartsWith("/geo ", StringComparison.Ordinal) ? alternate : primary,
                temperature: 0.2f);
            return default;
        }],
        tool: [(context, next, token) =>
        {
            if (context.Call.Name == "lookup" &&
                context.Call.Arguments.TryGetProperty("city", out var city) &&
                city.ValueKind == System.Text.Json.JsonValueKind.String &&
                city.GetString() == "Lima")
                next();
            return default;
        }]);

    return new AgentDefinition("assistant", "Help with geography.", primary,
        [lookup], middleware: middleware);
}
```

- Call `next` once to authorize the next layer after the callback returns.
  A second or expired call throws. Omission denies the action. Run and model
  denial fail the accepted run with `Rejected`. Tool denial consumes one call
  and returns a paired error to the model. Before callbacks run in registration
  order. Registered after callbacks unwind in reverse for each boundary,
  including on denial, failure and cancellation. They see the execution
  outcome before terminal storage commit. Only `RunEnded` confirms settlement.
- Callbacks share the run deadline and cancellation token. Await all work
  inside them. Exceptions stop dispatch or further rounds and are sanitized.
  A tool callback failure preserves any committed result, rejects outstanding
  calls and fails the run. An uncertain tool still interrupts execution.
  Log IDs and outcomes only. Treat accepted input and tool arguments as sensitive.
- Run callbacks receive the immutable accepted text in `context.Input`. Model
  callbacks can read the same text in `context.Run.Input`. The runner enforces
  `MaxInputChars` before acceptance. Neither context exposes provider metadata
  or the full conversation.
- Failed, cancelled or interrupted runs with zero model calls and zero tool
  calls remain in audit history only. Later model requests exclude each such
  turn in full, even when cancellation or timeout interrupted an input guard.
  A failed or interrupted guard can also leave a trailing steering batch.
  Exclude that unanswered batch while retaining committed tool pairs.
- Model layers may select a client and set a finite temperature from 0 to 2.
  Tool declarations always come from the registry. An explicit
  `next(retryOnce: true)` permits one retry for a non-cancellation provider
  exception before the first update of the first round. Every attempt runs
  model middleware and consumes a model call. The retry shares the original
  message lifecycle. No tool effect is retried.
- Use `next(arguments: jsonElement)` to replace a complete arguments object.
  The runner checks registry, schema, size and policy before tool middleware,
  after each rewrite and at dispatch. Keep `allowTool` free of side effects.
  All before callbacks in a batch finish before the assistant checkpoint so
  it records effective arguments with original IDs and names. Each tool's
  after callbacks run after its paired result checkpoint, in call order.
