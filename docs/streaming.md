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
agent fails before dispatch. Each model round receives the optional system instructions, stored history,
new input and committed output of the current run once.
There are no retries, automatic tools or extra calls in `RunAsync`.

`TextDelta` is provisional. A final reply requires nonempty assistant text with an explicit
`ChatFinishReason.Stop` and clean stream completion.
Replace displayed deltas with that committed message. Missing or invalid finish,
unsupported content and provider errors produce `RunError` with a sanitized
failure kind. Reasoning blocks are ignored. The sole terminal event is
`RunEnded`, after the [store commit](in-memory-store.md). A failing store write
throws because the runner cannot claim a committed outcome.

`RunAsync` consumes the same stream and returns the terminal result. Its
`Messages` contain only this run's committed output. Optional `Usage` keeps the
last provider-reported cumulative value for each token count in the most recent model call.
Missing counts remain null. Usage is returned to the caller only.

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
must be positive and include the exact boundary.

An oversized user input throws `ArgumentOutOfRangeException` before store
access or model dispatch. The response budget applies cumulatively across model rounds. A delta
that would exceed it is neither appended nor emitted. The runner awaits
provider disposal and fails with `RunFailure.Limit` without retrying or
committing provisional text. These per-turn limits exclude system instructions
and stored history. Full context selection is deferred.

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
  Retain dispatched turns and complete tool call/result pairs. Context selection
  and budgeting in #12 must preserve this rule.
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
