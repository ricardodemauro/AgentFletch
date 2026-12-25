# AgentFletch

A lightweight, C#-first framework for building AI agents. This repository is at the development-environment stage; no agent runtime has been implemented yet.

## V1 design

- [Architecture and proposed public API](docs/architecture.md)
- [Pi-compatible wire protocol and transport compatibility matrix](docs/pi-protocol.md)
- [Implementation milestones and acceptance gates](docs/milestones.md)

These are planned capabilities, not implemented features.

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
