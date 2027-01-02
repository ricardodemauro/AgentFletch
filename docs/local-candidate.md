# Local candidate notes · 1.0.0-local.16

This version identifies a disposable verification build for [#16](https://github.com/ricardodemauro/AgentFletch/issues/16).
No public release, tag, package publication or deployment is part of this process.

## Private browser demo

For Windows and WSL, see the [evaluation and outstanding gates](windows-evaluation.md).

Build the framework-dependent Linux x86-64 demo from **committed HEAD**.
Use a trusted clean checkout, a normal user, a trusted private home with
at least 1 GiB of temporary space and room for two archives, Bash, Git, Python 3, GNU tar,
coreutils and gzip. Match SDK 10.0.405, Node 24.22.3 and npm 11.19.1. Angular
22.3.4 and CLI 22.3.2 are pinned by the client lock. Keep the same compiler,
native tools and platform for comparisons.

Start with the existing approved caches. A cache miss stops the build. To prepare
empty caches, only with registry access approved, first export
`DOTNET_CLI_TELEMETRY_OPTOUT=1` and `NG_CLI_ANALYTICS=false`, then run
`(cd web/Client && npm ci --ignore-scripts)` and
`dotnet restore web/Host --locked-mode -warnaserror -p:NuGetAuditMode=all`.
The offline build is separate from current advisory checks. Use absolute paths
for custom `npm_config_cache` and `NUGET_PACKAGES` directories.

From the checkout root, use a new private destination for each build. Run the
block in a subshell. The browser check needs Chromium, Playwright, NSS certutil
and a free port 7246. Without them omit `--chromium` for the HTTP smoke only.

```bash
(
  set -eu
  umask 077
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 NG_CLI_ANALYTICS=false
  candidate=$(mktemp -d)
  echo "Private working directory $candidate"
  for copy in first second; do
    bash scripts/private-demo.sh "$candidate/$copy"
    (cd "$candidate/$copy" && sha256sum -c SHA256SUMS)
  done
  cmp "$candidate/first/SHA256SUMS" "$candidate/second/SHA256SUMS"
  cmp "$candidate/first/"*.tar.gz "$candidate/second/"*.tar.gz
  mkdir "$candidate/demo"
  tar -xzf "$candidate/first/"*.tar.gz -C "$candidate/demo"
  test "$(cat "$candidate/demo/COMMIT")" = "$(git rev-parse HEAD)"
  python3 web/tests/demo.py "$candidate/demo" --chromium
)
```

The [builder](../scripts/private-demo.sh) uses fresh Git exports, strips ambient
provider settings, maps debug paths and checks license notices against the
published dependency inventory. Tar ordering, ownership, timestamps and gzip
headers are normalized. Inspect contents before retaining the archive. A matching
checksum detects changes but cannot authenticate the sender. Never include owner
data. Keep only a verified archive and its checksum privately. After the process
exits, discard only your disposable working directory.

The [first-tester worksheet](first-tester.md) ships as `FIRST-TESTER.md` beside
[START-HERE.md](../web/Demo/START-HERE.md). End users need the .NET 10 SDK with
ASP.NET Core and normal browser trust for their own localhost certificate. The
automated check trusts a temporary certificate only in a disposable profile and
restores a stopped backup. This does not establish a cold desktop install. The
[developer publish path](../web/README.md#run-the-published-app) and NuGet
quickstarts below remain separate. No upload, distribution or invitation here.

### One local fact across two approvals

For a **mock-only** check, run `python3 web/tests/local_fact.py PUBLISH_DIRECTORY`
from the checkout with the same Linux browser prerequisites. Both 7246 and
11434 must be free on a dedicated test machine. Leave any real daemon out of
this exercise. The test owns the loopback receiver before starting the app.

1. Prepare the disposable reader export. The only file is a synthetic README.
   Approve a saved Source agent for the manual reader without a recipe. Read
   once, verify the Tuesday fact on line 1, sign out and stop the launcher.
2. Start the separate loopback launcher. Check the mock inventory, select
   `llama3.2:1b`, confirm its digest and approve a tool-free Verifier agent.
   The test acts as the owner, carrying only the checked line and its source
   into a new question. The receiver rejects tool declarations, unexpected
   conversation turns and the second line. A scripted answer cites line 1.
3. During a second inventory check, remove model access in another tab.
   No second chat request may arrive. Restart each mode separately and check
   both histories are read-only, with one successful read across both stores.

This tests the owner-mediated workflow and the dispatch boundary. The
reader's grant covers its isolated export, while the model has no filesystem
grant. A single agent with model and file access would need a separately
reviewed file-specific grant. The mock proves neither real answer quality
nor local inference. Keep the [loopback safeguards](../web/Demo/START-HERE.md#optional-ollama-loopback-session)
for any separate real test.

## Run the quickstarts

Use Linux, Python 3 and .NET SDK 10.0.405 with the .NET 10 and ASP.NET Core shared frameworks.
Allow NuGet restore and advisory data access. Model traffic stays on loopback.
From the checkout root run these commands.

```bash
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
python3 scripts/verify-packages.py
```

The [verification script](../scripts/verify-packages.py) packs Release libraries into an empty temporary
feed and creates independent console projects with dotnet new. It copies only sample and
fixture sources and trusted sample skills. Each project uses exact package references and
source mapping that reserves AgentFletch* for the feed. The script compares installed nupkgs byte
for byte with the feed, checks resolved assets, builds, verifies formatting and runs each program.
FileSystem, SkillCreator and Delegation each restore into a fresh private package cache.
The other projects share a temporary cache and restore one at a time. After Fixture passes,
Delegation runs alongside the skill and retrieval samples, so their logs can interleave.
Both paths must pass before the terminal check. The script deletes the feed, consumers and
databases on exit. Any failed assertion exits nonzero.

1. **Standalone C#** prints `Hello from C#`. [Program](../samples/Standalone/Program.cs) constructs
   a definition, a runner and a thread with a caller-owned [EchoClient](../samples/AgentFletch.Stdio/EchoClient.cs).
   Replace the echo with your own IChatClient without automatic tool execution. No DI or hosting required.
2. **SQLite** prints `SQLite reopened with one complete turn.` [Program](../samples/Sqlite/Program.cs)
   switches the store, migrates a private directory and reopens the same thread to verify the exact
   run and reply. Save the GUID separately in an application. Read [storage and recovery](sqlite-store.md)
   before retaining data or [adding an EF provider](sqlite-store.md#adding-another-ef-core-provider).
3. **Typed middleware** runs [Lookup and CreateAgent](../tests/PackageConsumer/Program.cs).
   The approved test adapter sends real streaming HTTP requests to a scripted local Kestrel server.
   A split function call selects a registered ITool&lt;Query,string&gt;. Calling next permits the
   lookup. Omitting it yields a rejection under the same call ID and zero invocations.
   Check the printed timing rows and `Middleware denial paired with zero invocations.`
   The final text is scripted. The consumer checks the actual outbound tool result separately.
4. **Stdio and WebSocket** share the [same fixture](../tests/PackageConsumer/Transport.cs).
   A child accepts a prompt over JSONL, performs the lookup and exits after settlement and EOF.
   The parent opens the child's SQLite thread, authenticates a loopback socket with a fresh
   in-memory secret, checks the previous messages, runs another turn, and reopens the database.
   Expect `stdio → SQLite restart → WebSocket → reopen passed.`

To drive the echo hosts separately, build with `dotnet build --no-restore -warnaserror`.
Run the [stdio Python reader](stdio.md#read-a-complete-reply) or
`dotnet run --file samples/WebSocketClient.cs` as in the [WebSocket guide](websocket.md).
Both examples keep reading until agent_settled.

### Install just core by hand

After the audited restore, use a fresh temporary directory outside the checkout.
This example uses the already restored abstraction package and queries only the local feed for installation.
Use the full script above for the cold consumer cache and online audit.

```bash
work=$(mktemp -d)
dotnet pack AgentFletch.slnx --no-restore -c Release -warnaserror \
  -p:Version=1.0.0-local.16 -p:GenerateRuntimeConfigurationFiles=false -o "$work/feed"
dotnet new console -f net10.0 --no-restore -o "$work/Demo"
cp samples/Standalone/Program.cs samples/AgentFletch.Stdio/EchoClient.cs "$work/Demo/"
(
  cd "$work/Demo"
  dotnet package add AgentFletch --version '[1.0.0-local.16]' --source "$work/feed"
  dotnet run -c Release --no-restore
)
```

Use a clean package cache or a new local version when repeating a manual install.
NuGet may reuse an older build of the same version. Remove the disposable directory after inspection.

## Package and API review

Each nupkg contains one net10.0 library DLL, its nuspec, README, license files (see [scope](../LICENSE-SCOPE.txt))
and NuGet container metadata. The frozen v1 reference retains its Apache-2.0 expression and original LICENSE. The pack-only runtime configuration override excludes
the extra runtimeconfig generated by EF design tooling. No host, test fixture, database,
provider SDK or third-party binaries are bundled. The script checks this file list,
dependency declarations, assembly references and prints exported types.

| Package | Direct dependencies | Public surface and resolved boundary |
| --- | --- | --- |
| AgentFletch | Microsoft.Extensions.AI.Abstractions 10.11.1 | Only external package in the standalone graph. AgentDefinition, AgentRunner, typed tools and middleware, events, message blocks, limits, store and queue contracts, in-memory store. |
| AgentFletch.Protocol | AgentFletch | PiDispatcher, PiConnection and PiModel. No dependency on a transport or database. |
| AgentFletch.Storage.Sqlite | AgentFletch, Microsoft.EntityFrameworkCore.Sqlite 10.0.16 | SqliteAgentStore and generated InitialStore migration. EF relational, Microsoft.Data.Sqlite, Microsoft.Extensions including DI, and SQLitePCLRaw remain in this adapter's dependency graph. EF Design stays private. |

No library C# signatures or schema changed for this candidate. The generated migration is
visible for tooling. Use SqliteAgentStore.OpenAsync to initialize storage. Provider and
transport configuration belongs to the application. Only the fixture consumer adds
Microsoft.Extensions.AI.OpenAI 10.11.1 and OpenAI 2.14.0, plus the ASP.NET shared framework.

The package audit reads restored nuspec licenses and lists notice files. Microsoft packages,
OpenAI and System.ClientModel in the consumer graphs declare MIT. SQLitePCLRaw 2.1.14
(bundle, core, native library package and provider) declares Apache-2.0. Preserve dependency
licenses and third-party notices when assembling an application, including those in
Microsoft.Extensions packages and System.Memory.Data. Review native assets for the target
platform before any redistribution. No Pi source, fixtures or runtime are redistributed.
See the [source inventory](pi-protocol.md#source-and-fixture-inventory).

## Synthetic baseline

On Debian 13 x64 with SDK 10.0.405 and runtime 10.0.16 in Release, one local run gave
the following elapsed milliseconds. One warm-up preceded ten sequential fresh in-memory
threads with a shared HTTP client and server, no injected delay, two streamed requests and
one native invocation each. The clock starts immediately before StreamAsync, after thread
and agent setup. Limits are two model calls, one tool call and ten seconds per run.

| Observation | Minimum | Median | Maximum |
| --- | ---: | ---: | ---: |
| Entry into ExecuteAsync | 0.879 | 1.018 | 6.651 |
| First nonempty TextDelta after the tool | 1.426 | 1.941 | 11.637 |
| RunEnded observed | 1.520 | 2.005 | 13.032 |

These figures include scheduling, loopback, serialization and runtime work.
They exclude database, client transport and real provider latency. Re-run the script
for individual observations. Timing varies with host load and has no pass threshold.

## Limits and verification gaps

- [Streaming and limits](streaming.md) describes provisional text, context selection,
  rejection, call caps, slow consumers, failure and cooperative cancellation. A stuck
  tool can keep the lease. A failed terminal commit cannot confirm completion. Never
  replay an uncertain effect. SQLite is plaintext and assumes trusted local file locks.
- Only the [Pi v1.11.0 text subset](pi-protocol.md) is supported. Prompt acceptance
  precedes completion. Wait for agent_settled and inspect durable run status for
  post-tool failures. Abort preserves unclaimed input and pauses automatic draining.
  To discard it, await clear_queue before abort and reconcile history and pending count.
  Claims or new arrivals can intervene. Socket disconnect detaches, while exclusive
  stdio shutdown requests cancellation. There is no event replay or cross-connection
  deduplication. Do not expose the local listener remotely.
- The suite covers synthetic .NET and Python clients, instrumented tools, real loopback
  HTTP/SSE, process termination and file-backed recovery. No upstream Pi CLI or TypeScript
  client, live model, billing, browser integration, remote service, second database provider,
  non-Linux platform or public package installation was validated here.
