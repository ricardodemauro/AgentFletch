# Offline Chat Completions fixture

From the repository root with .NET 10, run a finite script of replies in order.

```sh
dotnet run --project tests/AgentFletch.ChatFixture -- Tool Text
```

Copy the printed base URL (including `/v1`) into `base` in another terminal.
Use synthetic inputs only. Ctrl+C stops the server.

```sh
curl --noproxy '*' -H 'Content-Type: application/json' \
  -d '{"model":"fixture-model","messages":[{"role":"user","content":"city"}],"stream":true}' \
  "$base/chat/completions"
```

Each process or `await using` instance of `ChatServer.StartAsync` binds a fresh
OS-assigned port on 127.0.0.1. Start a new instance to reset. A valid request
atomically consumes one step and adds its JSON body to the in-memory
`Requests` snapshot in that order. Concurrent requests are ordered by admission
after body parsing. Headers are never captured. There is no authentication.
The server retains at most one body per scripted step. Exhaustion returns 409.

## Wire subset

Only POST /v1/chat/completions with a JSON object containing
`model: "fixture-model"`, a `messages` array and optional boolean `stream`
(default false). Other fields, including tool declarations, are recorded
without validation. Bad inputs return 400. The body limit is 64 KiB (413),
the connection limit is 32, the header timeout is 10 seconds and the request
deadline is 15 seconds including body reads and gates. Shutdown cancels
pending gates and requests and gives the host five seconds to stop.

- `Text` (one by default) returns one assistant choice with "Hello world"
  and finish reason `stop`. `Delay` waits one cancellable second before Text.
- `Tool` returns one `lookup` call with ID `call_fixture`, arguments
  `{"city":"Lima"}` and finish reason `tool_calls`.
- Normal JSON has a complete message. SSE sends an assistant role, two
  text or argument fragments, finish reason, a usage-only chunk and
  `data: [DONE]`. Frames use LF LF. Usage is always synthetic (3 input,
  2 output), independent of stream options.
- `RateLimit` and `Error` return 429 and 500 JSON errors. `Disconnect`
  aborts before headers. `Malformed` and `Truncated` send an initial SSE
  role then invalid JSON or a partial event at EOF without DONE. Both
  behave like Text for non-streaming requests.

For deterministic waits, pass a fresh `ResponseGate` to a `Step`, await
`Entered` after capture, then call `Release()` or cancel and await `Canceled`.
There is no model inference, automatic tool invocation or transcript validation.

## Provider integration

```sh
dotnet test --project tests/AgentFletch.ChatFixtureTests
```

The sibling test project alone references OpenAI 2.14.0 and
Microsoft.Extensions.AI.OpenAI 10.11.1 (Abstractions 10.11.1).
`Loopback.cs` constructs the SDK ChatClient with a dummy credential and
custom base URL, disables proxies, redirects and SDK retries, restricts
requests to the fixture route and calls `AsIChatClient()`. AdapterTests
checks actual deltas, usage, errors and cancellation. For JSON and SSE,
the test reads the function call, supplies a synthetic result manually,
then inspects both captured requests to verify matching assistant and tool
IDs. Raw HTTP tests check framing and broken streams independently of SDK
parser behavior. Neither project depends on the AgentFletch runtime.
