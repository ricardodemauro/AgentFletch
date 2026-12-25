#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
if ! command -v dotnet >/dev/null || ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.0\.'; then
  installer="$(mktemp)"
  trap 'rm -f "$installer"' EXIT
  curl --fail --silent --show-error --location https://dot.net/v1/dotnet-install.sh --output "$installer"
  bash "$installer" --version 10.0.405 --install-dir "$HOME/.dotnet" --no-path
  export DOTNET_ROOT="$HOME/.dotnet"
  export PATH="$DOTNET_ROOT:$PATH"
fi
bash scripts/bootstrap.sh
dotnet build AgentFletch.slnx --no-restore -m:1 -p:UseSharedCompilation=false
