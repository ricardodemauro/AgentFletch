# Local WebSocket reference host

From the repository root with the .NET 10 SDK and ASP.NET Core shared framework, run the [offline client](../samples/WebSocketClient.cs).

```bash
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
dotnet build --no-restore -warnaserror
dotnet run --file samples/WebSocketClient.cs
```

The script creates a disposable private SQLite directory, launches the built host, sends a text prompt and prints the [Pi records](pi-protocol.md) through agent_settled. It terminates that disposable child and deletes its data. The sample echoes input with no tools or external model. Use synthetic text only.

## Host and trust boundary

For persistent local use a trusted parent starts `dotnet samples/AgentFletch.WebSockets/bin/Debug/net10.0/AgentFletch.WebSockets.dll PRIVATE_DIRECTORY [SESSION_GUID]`. Without the GUID this parent authorizes a new echo session at startup. Supply only a directory and session the caller owns. Send 32 fresh cryptographically random **raw bytes** through redirected stdin. Read one endpoint line from stdout. Keep the credential out of arguments, URLs, logs, model input and history. Restart with a fresh secret to rotate it.

The host listens on a random port on 127.0.0.1 only. Native clients connect directly without a proxy to `ws://127.0.0.1:PORT/sessions/GUID` and set the HTTP upgrade header `Authorization: Bearer BASE64` using standard Base64 of those bytes. No query string. Possession authorizes all conversation, tool and queue operations for exactly that session. Each upgrade checks the credential, path and origin before attaching. Unknown or incompatible sessions fail closed. The GUID alone grants nothing. The host denies new_session, and the codec rejects client-supplied paths, thread selectors and unsupported commands.

An authorized native client may omit Origin. The default rejects every supplied Origin. Embedders can pass exact canonical HTTP(S) origins in allowedOrigins. An origin never replaces authentication. Browser JavaScript cannot directly set this bearer header with the standard WebSocket constructor. A browser integration needs its own secure host authentication and session policy. Do not expose or forward this plaintext listener. Any separate remote host needs TLS (wss), authenticated principals, explicit per-session and creation authorization, exact browser origin checks, request and rate limits, secret-safe logging and appropriate tool restrictions.

## Embedding

Share one PiDispatcher for a store and agent across local viewers and transports. The [stdio process](stdio.md) assumes exclusive shutdown ownership. Avoid using an exclusive process to manage a shared session. The store still rejects competing run starts across instances. Other hosts cannot subscribe to live events through SQLite.

```csharp
var secret = RandomNumberGenerator.GetBytes(32);
await using var host = await LoopbackHost.StartAsync(dispatcher, authorizedThread, secret, token);
// Give the trusted client host.Endpoint and the secret over private IPC.
await host.WaitForShutdownAsync();
```

- Send one complete UTF-8 JSON object per text message. Fragments may split code points. The default and maximum command size is 512 KiB. Lower it with maxCommandBytes. Binary, invalid UTF-8, oversize and backlog overflow end the connection (1003, 1007, 1009 and 1008 when a close frame can be delivered). Malformed JSON gets the shared parse failure.
- Up to 16 upgraded sockets, 32 pending commands per socket, sequential dispatch and one independent writer. Output allows 256 queued records and 16 MiB total per viewer plus one in-flight record of at most 8 MiB. A five-second send deadline, output overflow or I/O failure disconnects that viewer. A failed write can lose the response. Never infer rejection from disconnect.
- A viewer disconnect discards unaccepted input. Accepted work belongs to the host, even with no viewers. Reconnect with authorization and issue get_state and get_messages. Only new events are delivered. No replay of earlier deltas. A duplicate command ID on one connection fails, but IDs provide no cross-connection idempotency. Never resend a prompt or uncertain tool effect automatically.
- Explicit abort pauses automatic draining and waits for safe settlement, even if the requester disconnects before acknowledgement. Unclaimed inputs stay pending until clear_queue or explicit offline host drain. To remove pending work first, await clear_queue before abort. Other clients can enqueue and the runner can claim between commands. Inspect pendingMessageCount and history after agent_settled. See [abort and recovery](pi-protocol.md#abort-and-recovery).
- Disposing the listener detaches viewers. The exclusive sample process separately stops its session on shutdown. If settlement fails or exceeds five seconds, inspect durable state and follow [operator recovery](sqlite-store.md#operator-recovery-after-a-process-exit) before reuse.

## Verification

```bash
dotnet test --no-build --project tests/AgentFletch.ChatFixtureTests
```

[WebSocketTests](../tests/AgentFletch.ChatFixtureTests/WebSocketTests.cs) uses .NET ClientWebSocket and loopback Kestrel. ProcessParity drives the stdio fixture subprocess and socket with the same approved test-only OpenAI adapter against a local HTTP fixture, the same public labels and a harmless lookup. It compares ordered JSON structurally for prompt, steer, duplicate ID, follow_up, state, history, streamed text, tool calls and abort. Only timestamps and generated session GUIDs are normalized. Other tests cover framing, permissions, two viewers, cross-process SQLite contention, a stalled writer, cancellation and reattachment. No upstream Pi client, live provider, remote host or browser is exercised.
