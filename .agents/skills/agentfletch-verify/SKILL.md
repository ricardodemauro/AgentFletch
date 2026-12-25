---
name: agentfletch-verify
description: Use to set up AgentFletch, verify a change or PR, reproduce CI failures or check the resolved dependency graph.
---

1. From the root compare `git rev-parse HEAD` and `git status --short` with the requested revision and worktree. Verify the remote base SHA and ancestry. Isolate unrelated edits and record both base and tested SHA.
2. Follow [development setup](../../../README.md). Use `bash scripts/bootstrap.sh` with .NET 10 or `bash scripts/setup-codex.sh` in Cloud (installs 10.0.405 if missing). For a home install, repeat in each new shell before running checks.

```bash
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
```

3. Reproduce the behavior through the user's public entry point, including a failure case. For repository skills, check discovery from the checkout and distinguish metadata validation from invocation.
4. Run [CI](../../../.github/workflows/ci.yml) from the root.

```bash
dotnet --info
dotnet tool restore
dotnet ef --version
dotnet restore AgentFletch.slnx -warnaserror -p:NuGetAuditMode=all
dotnet build --no-restore -warnaserror
dotnet test --no-build
dotnet format AgentFletch.slnx --verify-no-changes --no-restore
```

5. Fail on warnings or audit failures. Check [CoreDependencyTests](../../../tests/AgentFletch.ContractTests/CoreDependencyTests.cs) ran against restored assets. Never suppress checks, disable tests or substitute filtered runs. Report SDK, commands, suite counts, skips, gaps and CI link for the exact PR head. Recheck main after an authorized merge.
