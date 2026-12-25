# Stdio reference host

Run from the repository root with the .NET 10 SDK. The sample uses an offline echo IChatClient, no tools and a private SQLite directory. Use a trusted local parent process and disposable data. Start the built DLL directly so build messages cannot enter the protocol pipe.

```bash
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
dotnet build --no-restore -warnaserror
state=$(mktemp -d)
host=samples/AgentFletch.Stdio/bin/Debug/net10.0/AgentFletch.Stdio.dll
printf '%s\n' '{"id":"s","type":"get_state"}' | dotnet "$host" "$state"
```

Save the returned `data.sessionId`. To reopen a session in the same directory, pass its GUID as the second argument after `"$state"`. Without a GUID each start creates a new session. Read get_state again after new_session. The caller controls the directory and session selection. Never take either from an untrusted request. The host assumes exclusive use, permission to create sessions and a trusted client with access to all conversation and queue data. Restrict session creation and process lifetime in the parent.

## Read a complete reply

This Python 3 example follows the binary pipe pattern in [Pi v1.11.0 rpc.md](https://github.com/earendil-works/pi/blob/968e93846beaa5c881d32ed95dd8b7be072e323f/packages/coding-agent/docs/rpc.md) with AgentFletch as the child. Stderr goes to the terminal. If redirected, drain it independently. Keep stdin open until settlement. The upstream Pi CLI, Bun and TypeScript RpcClient were not used.

```bash
python3 - <<'PY'
import json, subprocess, tempfile
host = "samples/AgentFletch.Stdio/bin/Debug/net10.0/AgentFletch.Stdio.dll"
with tempfile.TemporaryDirectory() as directory:
    p = subprocess.Popen(["dotnet", host, directory], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    try:
        message = "Hello 😀\u2028a\u2029b"
        request = {"id": "p", "type": "prompt", "message": message}
        p.stdin.write(json.dumps(request, ensure_ascii=False).encode("utf-8") + b"\n")
        p.stdin.flush()
        reply = json.loads(p.stdout.readline())
        assert reply["id"] == "p" and reply["success"] and reply["data"]["disposition"] == "started"
        text = ""
        while line := p.stdout.readline():
            record = json.loads(line)
            if record["type"] == "message_update":
                update = record["assistantMessageEvent"]
                if update["type"] == "text_delta":
                    text += update["delta"]
            if record["type"] == "agent_settled":
                assert not record["aborted"] and text == message
                print(ascii(text))
                break
        else:
            raise RuntimeError("Missing settlement")
        p.stdin.close()
        assert p.stdout.read() == b"" and p.wait(timeout=10) == 0
    finally:
        if p.poll() is None:
            p.kill()
            p.wait()
PY
```

## Embed the adapter in a process

Use [StdioHost](../samples/AgentFletch.Stdio/StdioHost.cs) from the process entry point. Supply a configured IChatClient through the agent, a store and a stable public model identity as described in the [protocol guide](pi-protocol.md#host-entry-point). Keep provider SDKs in your application. Return directly from Main so a blocked OS read or write cannot keep a failed process alive. Keep application logs off stdout.

```csharp
var agent = new AgentDefinition(agentId, instructions, configuredClient, tools);
var dispatcher = new PiDispatcher(store, agent, new PiModel(api, provider, modelId));
return await StdioHost.RunAsync(dispatcher, authorizedThreadId);
```

- The reader splits only on LF bytes, removes one optional preceding CR and passes complete records to the shared strict UTF-8 codec. The command limit is 512 KiB excluding framing. Invalid or oversized records yield one parse failure at LF. Unterminated input at EOF is a transport failure. No partial command executes.
- Up to 32 complete commands wait for sequential dispatch. A full backlog fails the connection. A separate writer drains the existing 256-record, 16 MiB dispatcher buffer, holding at most one additional record of up to 8 MiB. A blocked write gets five seconds before shutdown starts. Broken output is detected on write. A failed pipe can truncate the last record.
- EOF closes admission, processes complete buffered commands, requests cancellation of any remaining local episode and awaits safe settlement and output drain. SIGINT, failed I/O or overflow initiates shutdown and can discard unaccepted commands. Ordinary PiConnection disposal only detaches. The exclusive process host explicitly stops its session through PiDispatcher, including after rebinding.
- Shutdown has its own five-second deadline covering dispatch, cancellation, settlement and flush. Exit 0 indicates orderly EOF, including when a model failed or a run was cancelled. Inspect the protocol for run outcome. Exit 1 indicates interruption, startup or transport failure. Exit 2 indicates the shutdown deadline expired. Never infer settlement or replay input from an exit code. Check persisted state after a failure. A tool may have changed external state. An executing lease survives an abrupt exit until [explicit operator recovery](sqlite-store.md#operator-recovery-after-a-process-exit).
- Abort preserves unclaimed work and pauses automatic draining. Await clear_queue before abort if discarding pending messages. The pair is non-atomic. Recheck get_state and get_messages after agent_settled. Use clear_queue or explicit offline host drain after reconciliation. See [abort and recovery](pi-protocol.md#abort-and-recovery).

## Repeat the process tests

```bash
dotnet test --no-build --project tests/AgentFletch.ChatFixtureTests
dotnet test --no-build --project tests/AgentFletch.IntegrationTests
```

[StdioTests](../tests/AgentFletch.ChatFixtureTests/StdioTests.cs) starts the sample and a separate test-only executable using the same host with the approved loopback HTTP adapter, gated fixture and harmless lookup tool. It exercises binary framing, live commands, tool IDs, queues, abort, EOF, model errors, interrupted effects and unread or broken stdout. [PiTests](../tests/AgentFletch.IntegrationTests/PiTests.cs) exercises the shared record and byte limits. Coverage is limited to the [documented subset](pi-protocol.md). No public provider calls or upstream client compatibility claims.
