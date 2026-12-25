# AgentFletch

A lightweight, C#-first framework for building AI agents. The [streaming runner with explicit typed tools](docs/streaming.md) works with a caller-supplied IChatClient and either an in-memory store or a [local SQLite store](docs/sqlite-store.md).

## V1 design

- [Architecture and proposed public API](docs/architecture.md)
- [Pi-compatible wire protocol and transport compatibility matrix](docs/pi-protocol.md)
- [Implementation milestones and acceptance gates](docs/milestones.md)

The [optional protocol adapter](docs/pi-protocol.md#host-entry-point) accepts complete UTF-8 command records. Run the [offline stdio sample](docs/stdio.md) with .NET 10. Try the [loopback WebSocket sample](docs/websocket.md) with the same Pi records.

## Development

Use .NET 10. The SDK version selector permits stable .NET 10 feature and patch updates. EF Core SQLite and the local EF CLI tool are pinned to 10.0.16. The main library has no dependency on EF Core; persistence is isolated in AgentFletch.Storage.Sqlite.

### VS Code / Dev Containers

Install the Dev Containers extension and a Docker-compatible runtime, open the repository, then select **Dev Containers: Reopen in Container**. The container installs the C# extension and restores dependencies and the local EF CLI automatically.

### Existing .NET 10 installation

```bash
bash scripts/bootstrap.sh
dotnet build AgentFletch.slnx --no-restore
dotnet ef --version
```

### Codex Cloud

Select this repository and main branch, then use `bash scripts/setup-codex.sh` as the setup script. The script installs .NET SDK 10.0.405 if .NET 10 is missing, restores tools and packages, and builds the solution. If the SDK was installed locally in the home folder rather than preinstalled, add `$HOME/.dotnet` to the task PATH before later commands.

No provider keys or external services are required to build this scaffold.

If Codex installed the SDK locally, run these commands in each new task shell before building. Setup script exports only last for the setup process.

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
dotnet --info
```

### Verify the scaffold

From the repository root, run the same checks as CI. Restore audits both direct and transitive packages. Any restore or build warning fails CI.

```bash
dotnet tool restore
dotnet ef --version
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
dotnet build --no-restore -warnaserror
dotnet test --no-build
dotnet format AgentFletch.slnx --verify-no-changes --no-restore
```

The .NET 10 test runner uses Microsoft.Testing.Platform and xUnit. Unit tests load the core library, contract tests inspect its resolved dependencies, and integration tests use the SQLite provider through the storage project. The SQLite smoke test writes to a temporary file, reopens it, reads the value and removes the database. Run the storage suite, including migration, concurrency, rollback and child-process recovery tests, with `dotnet test --project tests/AgentFletch.IntegrationTests --no-build`.

To verify the Dev Container, reopen the checkout in VS Code, confirm the post-create bootstrap succeeds as `vscode`, then run `dotnet --info` and the checks above inside the container. Host checks alone do not verify the container.
