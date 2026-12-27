# Delegation console

Use Linux, .NET SDK 10.0.405 with the ASP.NET shared framework, Python 3 and
NuGet access for restore and audit. From a clean checkout run

```sh
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
python3 scripts/delegation.py
```

Run the printed `dotnet ".../Delegation.dll"` command. Keep the printed root
ID. Each launch creates a fresh private SQLite session unless you append
`--open ROOT` to **that same DLL** after exit. The session pointer and owner
file live alongside the local build. Use one console per session and only
trusted local files. Delete the printed private build directory after use.
It contains plaintext synthetic history, recovery evidence and cached packages.

## Walkthrough

Send one line at a time. Ready means the console accepts commands. Use
`join` to wait for your current prompt and `status` to see task IDs, outcomes,
pending parent notices and committed parent text. Background worker replies
appear in status. Use fresh sessions for independent examples. Release the
named HTTP gates promptly within the fixture's 15-second request deadline.

| Input | What to look for |
|---|---|
| `transfer`, then `release parent` at Gate parent | A separate handoff root with three consecutive runs on one thread. The lead transfers to the reviewer and receives ownership back. |
| `linked`, then `status` | Wait for the lead's city question. Type `Lima`. Check status again for the resumed child's Peru result and the lead's reply. |
| `continue` | Wait for Independent progress before `release continue`. The child can finish later. |
| `detach` or `clarify` | The lead finishes and prints a task ID. Check status for a later result or question. Reply `Lima` through the lead. |
| `one`, then `two` after the first parent ends | Two independent gated tasks. Type `busy`, wait for Gate parent and `abort`. Use `cancel TASK` for the second task, `release one` for the survivor and `resume` after checking status. |
| `manual`, then `fail` | Disable automatic wakes. The child gets a synthetic HTTP error. Reopen the root and use `wake DELIVERY` from status. Repeating the request returns false. |
| `backlog`, then `queue` at Gate wake and `release wake` | A queued follow-up during a detached parent wake becomes host work with no delivery ID. |

The console denies `abort` during a handoff. It targets only the delegation
root. Use `resume` only on an idle paused root after checking for outstanding
effects. A worker wake owns the receiving run until settlement. The host
rechecks readiness when a delivery loses eligibility before admission.

Use `quit` after work settles. Shutdown joins outstanding streams and workers.
A cancelled request does not undo an external effect. A timeout, ambiguous
commit or unexplained active run requires [operator review](../../docs/sqlite-store.md#durable-delegation).
Recovery commands require `--audit --open ROOT` and a trusted local owner.
Use only in the two disposable tests after confirming the original process
has exited and reconciling the actual local effect.

- With `marker`, kill after flush. Inspect the single marker, then use
  `recover` and separately `clear`. Never clear an unresolved effect.
- With a single `backlog` task, kill at Gate wake. Inspect the admitted
  result and lookup marker. Only `recover-wake RUN confirmed` for that
  active receiving run with no tool invocations can interrupt it. This
  command attests to exit and reconciliation. The receipt stays spent.
  Check status, explicitly resume, then reopen again to verify no replay.

## Trust and limits

The local session owner controls dispatch. The sample authorizes the optional
viewer for the first assignment only. Use `observe TASK`, `read` and `revoke`.
Each display rechecks the root grant. The view receives only ITaskObservation
with its fixed task and child thread, including potentially sensitive question
and outcome text. No viewer operation accepts child input. Cancellation is a
separate owner action. This single-user demonstration assumes private local
storage. A shared application must supply its own authenticated authorization.

`--audit` enables trusted test diagnostics including the full ledger projection,
negative access probes and the marker scenario. Never route that output to
the viewer. There is one AgentRunner, one host pump bounded by the root plus
four open children and an optional two-consumer DelegationWorker. SQLite
serializes writes. Retained history, task scans and fixture request memory grow
with use. Keep sessions short. No throughput or distributed execution guarantee.

## Repeatable checks

`python3 scripts/delegation.py --test` packs once and runs the console through
stdin with isolated sessions and independent process restarts. The complete
`python3 scripts/verify-packages.py` gate shares its four-package feed and adds
actual PiDispatcher rejection of both child modes in the Protocol consumer.
The delegation project is generated outside the checkout from an explicit
source list, exact package references and a cold cache. Both commands print
SHA-256 hashes and remove test directories. The HTTP fixture uses only loopback,
a dummy credential, scripted SSE and actual C# tools. No live provider is tested.

Run `python3 scripts/terminal.py --test` separately for the frozen 223-record
stdio/WebSocket comparison. Delegation commands are local application input.
See the [design and acceptance matrix](../../docs/t06-package-cli.md) for
API scope and review gates.

## Phase A · Ordinary runner acceptance

The default remains the loopback console. The package gate also runs
`dotnet "<printed-path>/Delegation.dll" --phase-a-test` with a private
loopback peer, dummy credentials and temporary ledgers. This tests the
ordinary runner, SQLite, pinned streaming adapter and real socket handling
offline. It never grants live access.

After independent implementation review and separate bounded authorization,
the [Phase A command](../../docs/live-delegation.md) runs one fixed sequence.
It takes no user data or key arguments. No second invocation is authorized.
Use Linux and the exact reviewed private build. Stop on any nonzero exit,
missing `Phase A verified`, unknown charge or unverified prerequisite.

The reviewer must independently verify the actual managed proxy and account
before provisioning a single private, nonreplaceable-by-other-users approval
file at `~/.agentfletch-phase-a` in the approved runtime. Keep that home
and build fixed. No approval is included in this repository. This is a
trusted single-user boundary. Anyone who can replace that file or executable
can defeat a local allowance. Do not copy, reset or provision it twice.

The file is one UTF-8 JSON object, mode 0600, at most 4096 bytes, with
the exact [PhaseApproval](PhaseWire.cs) fields. Use the uppercase DLL
SHA-256 for Build, exact Model, reviewed endpoint Slug, matching returned
Provider, configured Proxy URI without credentials and UTC Until within
an hour. Each Boolean records evidence required from the reviewer.

- FreeRouteOnly requires one exact free endpoint with verified pricing,
  tool and streaming support and unambiguous returned identity.
- NoByokOrExtras covers account and shared keys, plugins, search, paid
  defaults, overrides and fallback.
- PostOnlyPlaceholder requires a managed OPENROUTER_API_KEY placeholder
  scoped to the precise HTTPS completion POST. Never supply an actual key.
  The public catalog GET must remain unauthenticated.
- NoDirectOrReplay requires blocked direct egress, verified proxy routing
  and no upstream replay. The socket tests cover the client only.

Do not infer these facts from successful probes. The executable checks
the review record, configured proxy, catalog and wire evidence. It cannot
independently inspect upstream proxy behavior or private account settings.
If evidence is missing, leave the file absent. The console consumes the
approval before dispatch and appends reservations and verified usage to
that same file. An unmatched reservation means unknown usage. Preserve
the file for reconciliation. The temporary synthetic database is removed
on exit. No paid mode, cloud alternative or delegation step is enabled.
