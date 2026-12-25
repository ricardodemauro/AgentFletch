# Text-only runs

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
agent fails before dispatch. After `MessageStarted`, one streaming call receives
the optional system instructions, stored text history and new input once.
There are no retries, automatic tools or extra calls in `RunAsync`.

`TextDelta` is provisional. Only nonempty assistant text with an explicit
`ChatFinishReason.Stop` and clean stream completion can become `MessageEnded`.
Replace displayed deltas with that committed message. Missing or invalid finish,
unsupported content and provider errors produce `RunError` with a sanitized
failure kind. Reasoning blocks are ignored. The sole terminal event is
`RunEnded`, after the [store commit](in-memory-store.md). A failing store write
throws because the runner cannot claim a committed outcome.

`RunAsync` consumes the same stream and returns the terminal result. Its
`Messages` contain only this run's committed output. Optional `Usage` keeps the
last provider-reported cumulative value for each token count in the call.
Missing counts remain null. Usage is returned to the caller only.

## Text limits

Configure each agent with, for example,
`limits: new RunLimits(maxInputChars: 65_536, maxResponseChars: 262_144)`.
These defaults count UTF-16 code units (`string.Length`), so a supplementary
character such as 😀 uses two units even across split deltas. Both limits
must be positive and include the exact boundary.

An oversized user input throws `ArgumentOutOfRangeException` before store
access or model dispatch. The response budget applies cumulatively. A delta
that would exceed it is neither appended nor emitted. The runner awaits
provider disposal and fails with `RunFailure.Limit` without retrying or
committing provisional text. These per-turn limits exclude system instructions
and stored history. Full context selection is deferred.

## Cancellation and disposal

Before acceptance cancellation throws. After acceptance keep reading to see
`Cancelled` or, on deadline, `Failed` with `Timeout`. The deadline starts at
acceptance. Cancellation requests shutdown and cannot undo a settled result.
The runner buffers one delta with backpressure while assembling the final text.
Breaking out of `await foreach` disposes the enumerator, requests cancellation
of outstanding work and awaits settlement. Manual consumers must also dispose
the enumerator. To interrupt a pending read, cancel its token and await the
read before disposal.

The thread stays busy until the provider finishes, including async disposal.
If a provider ignores cancellation indefinitely, the pending read or disposal
can wait indefinitely and the lease remains held. Other threads can continue.
