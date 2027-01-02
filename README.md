# AgentFletch

See [licensing scope](LICENSE-SCOPE.txt) for the prospective [MITNC-1.1](LICENSE) source-available terms and preserved [Apache-2.0](LICENSES/Apache-2.0.txt) rights.

A lightweight, C#-first framework for building AI agents. The [streaming runner with explicit typed tools](docs/streaming.md) works with a caller-supplied IChatClient and either an in-memory store or a [local SQLite store](docs/sqlite-store.md).

## Try the local candidate

Follow the [illustrated no-key walkthrough](docs/first-run.md). See the [private preview readiness matrix](docs/preview-readiness.md) for verified workflows and open gates.

Keep private trial notes in the [offline worksheet](docs/first-tester.md). See [feedback and changes](CONTRIBUTING.md) and [security guidance](SECURITY.md) before sharing anything.

For a local container build, see [Docker Compose](docs/docker.md). Use a trusted checkout and a private Docker engine.
For a separate [PostgreSQL development volume](docs/postgres-compose.md), use the database-only project. The app still uses SQLite.

Have a private Linux x86-64 web publish folder? Follow [Start here](web/Demo/START-HERE.md) and run `./start-demo` for an offline conversation. No public download is available. Developers can [build and verify a private demo](docs/local-candidate.md#private-browser-demo).

See the [V3 local scheduling walkthrough](docs/v3-handoff.md) for draft planning and isolated scripted runs.

See the [V2 local handoff and acceptance limits](docs/v2-handoff.md). Try [private browser chat](web/README.md) with SQLite, local demos or opt-in Ollama and OpenRouter text chat.

Run `python3 scripts/terminal.py` for the [interactive terminal and restart walkthrough](samples/Terminal/README.md). Use `python3 scripts/terminal.py --test` for the automated stdio and WebSocket comparison.

With the .NET 10 SDK, ASP.NET Core shared framework and Python 3, run from the checkout root on Linux.

```bash
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
python3 scripts/verify-packages.py
```

This builds a temporary NuGet feed and runs eight isolated consumer projects before checking the delegation CLI.
The [search-web sample](samples/SearchWeb/README.md) checks skill selection and typed tool access offline. It also offers separate opt-in Ollama retrieval and DDGS checks.
Use `python3 scripts/delegation.py` after restore for the interactive
[delegation console](samples/Delegation/README.md) with handoff, linked review,
detached workers and SQLite restart. Start with the
[standalone echo](samples/Standalone/Program.cs), then try [SQLite](samples/Sqlite/Program.cs)
and the [typed tool and middleware](tests/PackageConsumer/Program.cs). The latter uses
a loopback HTTP model and drives both transports on one durable thread. See the
[quickstarts and local candidate notes](docs/local-candidate.md) for expected output,
manual installation, package contents and known limits. No provider account required.

## Predefined agents

The [v2 registry guide](docs/v2-design.md) shows how to select skills, declare permitted targets and supply optional workspace metadata. Use the opt-in [same-thread handoff API](docs/t02-handoff.md) for immediate transfer and return between registered agents. For child threads, see [linked delegation](docs/t03-linked-delegation.md) and
[detached tasks](docs/t04-detached-workers.md). The optional AgentFletch.Workers
library runs detached tasks in memory or [on SQLite](docs/sqlite-store.md#durable-delegation).
The application starts and stops the worker and authorizes recovery.

## V1 design

- [Architecture decision records](docs/adr/README.md) and [optional model middleware](docs/model-middleware.md)
- [Architecture and proposed public API](docs/architecture.md)
- [Pi-compatible wire protocol and transport compatibility matrix](docs/pi-protocol.md)
- [Implementation milestones and acceptance gates](docs/milestones.md)

The [optional protocol adapter](docs/pi-protocol.md#host-entry-point) accepts complete UTF-8 command records. Run the [offline stdio sample](docs/stdio.md) with .NET 10. Try the [loopback WebSocket sample](docs/websocket.md) with the same Pi records.

## Development

Use .NET 10. The SDK version selector permits stable .NET 10 feature and patch updates. EF Core SQLite and the local EF CLI tool are pinned to 10.0.16. The main library has no dependency on EF Core; persistence is isolated in AgentFletch.Storage.Sqlite.

### VS Code / Dev Containers

See [Python tooling and skill authoring](docs/skill-authoring.md) for the isolated environment and approved DDGS checks.

Install the Dev Containers extension and a Docker-compatible runtime, open the repository, then select **Dev Containers: Reopen in Container**. The container installs the C# extension and restores dependencies and the local EF CLI automatically.

### Existing .NET 10 installation

```bash
bash scripts/bootstrap.sh
dotnet build AgentFletch.slnx --no-restore
dotnet ef --version
```

### Codex Cloud

Select this repository and main branch, then use `bash scripts/setup-codex.sh` as the setup script. The script installs .NET SDK 10.0.405 if .NET 10 is missing, restores tools and packages, and builds the solution. If the SDK was installed locally in the home folder rather than preinstalled, add `$HOME/.dotnet` to the task PATH before later commands.

No provider keys are required to run the examples after restore.

If Codex installed the SDK locally, run these commands in each new task shell before building. Setup script exports only last for the setup process.

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
dotnet --info
```

### Verify the solution

From the repository root, run the same checks as CI. Restore audits both direct and transitive packages. Any restore or build warning fails CI.

```bash
dotnet tool restore
dotnet ef --version
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
dotnet build --no-restore -warnaserror
dotnet test --no-build
dotnet format AgentFletch.slnx --verify-no-changes --no-restore
dotnet ef migrations has-pending-model-changes --project src/AgentFletch.Storage.Sqlite --no-build
python3 scripts/verify-packages.py
```

The .NET 10 test runner uses Microsoft.Testing.Platform and xUnit. Unit tests load the core library, contract tests inspect its resolved dependencies, and integration tests use the SQLite provider through the storage project. The SQLite smoke test writes to a temporary file, reopens it, reads the value and removes the database. Run the storage suite, including migration, concurrency, rollback and child-process recovery tests, with `dotnet test --project tests/AgentFletch.IntegrationTests --no-build`.

To verify the Dev Container, reopen the checkout in VS Code, confirm the post-create bootstrap succeeds as `vscode`, then run `dotnet --info` and the checks above inside the container. Host checks alone do not verify the container.
