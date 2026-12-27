# AgentFletch v1 terminal gate

Use Linux, Git with the candidate commit available locally, Python 3 and the .NET 10 SDK with ASP.NET Core (CI uses 10.0.405). From the repository root run

```bash
python3 scripts/terminal.py
```

Run the **dotnet command printed at the end**. Keep it for reconnecting. The default creates a new thread and launches a stdio host process. The startup banner reads the loaded core assembly version. Wait for the initial State line. Type each line below, waiting for Idle after each prompt.

```text
lookup Lima
recall
/state
/history
/quit
```

The local HTTP fixture streams a tool request, then uses the returned value in its next response. Expect a lookup start and end with the same call ID, Peru, and SQLite Completed. Copy the Thread GUID. Repeat the printed command with `--open GUID --ws` appended. Check `/history` and try `recall` again. The fixture only finds Peru if the model request actually includes the prior tool result. Omitting `--open GUID` starts a new conversation. Rebuilding creates a separate disposable installation.

## Controls and faults

- Type `slow`. Once Waiting appears, type `/steer redirect`, then `/follow later`. Wait for each acknowledgement and type `/release` within 15 seconds. Check the two stored run statuses and order in `/history`. Ordinary unscripted messages receive the fixture's Hello world.
- Repeat with `slow` and `/follow paused`. Use `/abort`. Wait for abort OK and check `/state` for one pending input. Use `/clear` before another prompt. To discard queued work before cancellation instead, wait for clear_queue OK before sending `/abort`. The pair is non-atomic. Abort pauses the queue.
- Type `deny` then `write`. Middleware rejects the first call. Only the second appends a synthetic city to `state/GUID.notes.txt` beside the DLL. A rejected call can still yield a completed run. Check the separate invocation status.
- Try `429`, `500`, and `truncate`. Expect Failed Model after one request per input. The partial text of a truncated stream is provisional and absent from history. Idle only means settled. The CLI reads the stored run outcomes and invocation statuses after agent_settled.
- On a fresh thread try `interrupt`, which appends a note then waits. Abort after the write. An Uncertain invocation requires manual reconciliation. This sample blocks new prompts on that thread, including after restart. Do not repeat the write. Use a fresh thread for further experiments.
- Quit with `/quit` when idle. Use synthetic text only. This line-oriented console can interleave typing and output. It does not implement a terminal editor. No Pi switch_session or session file is synthesized.

## Reproduce the gate

```bash
python3 scripts/terminal.py --test
```

Both commands clone the local repo into a fresh private temporary directory, check out **1816372b7eb21443a1fbc7066e0dcaef5dff1cf4**, audit the solution restore and pack **1.0.0-local.16** there. The launcher checks package metadata including repository commit, payloads, dependencies, cache bytes and the restored package graph. It stages the sample, existing host sources, HTTP fixture and adapter outside the repo. No library project references. NuGet source mapping directs AgentFletch packages to the fresh local feed. Other dependencies and audit data require NuGet access during setup. The app uses the approved Microsoft.Extensions.AI.OpenAI 10.11.1 and OpenAI 2.14.0 pins.

The interactive installation persists under the printed temporary directory until removed or cleaned by the OS. SQLite and note files are in the DLL's private state directory. Use one client at a time under a trusted local account. The account owns all demo threads. The stdio child gets the selected GUID over local process startup. The WebSocket host binds that single thread, with a fresh in-memory random bearer and a loopback-only client. The model adapter rejects other destinations and disables redirects, proxy and SDK retries. No external model or credentials required. The mock is local and unauthenticated, for trusted disposable environments only.

The automated command removes its temporary directory on exit. It drives real stdin, prints a synthetic transcript, collects inbound Pi records separately via `--trace` on stderr and compares parsed JSON in order, excluding generated timestamps and session IDs. Never enable tracing with private data. See [the Pi subset](../../docs/pi-protocol.md) and [CI](../../.github/workflows/ci.yml) for broader transport tests. This is a local package consumer check. It does not validate a live provider, upstream Pi client, hostile multi-user environment, OS-level network isolation or production deployment. Review of the exact head and explicit approval remain required before v2.

## Compare a release candidate with the frozen packages

Run this optional check from a clean checkout with both commits available locally.

```bash
python3 scripts/terminal.py --compare-current
```

The command snapshots the commit at HEAD. It builds the same terminal sources and loopback fixtures from that commit twice, using separate package feeds, caches and state directories for HEAD and the frozen revision. Uncommitted library and client changes are excluded. Each process must report the exact package version and source commit at startup.

The check runs the existing scenario over stdio and WebSocket for each build. All four transcripts must contain 223 ordered records and match the frozen stdio reference. Only generated `timestamp` and `sessionId` fields are excluded, including in nested history. The command reports the first differing record (one-based) or count mismatch and saves all four normalized JSONL traces in a private temporary directory on failure. A failed scenario may have only the records from completed stages. Use synthetic inputs only and remove the diagnostic directory after inspection. Successful runs leave no traces. The default `--test` gate continues to exercise only the frozen packages.
