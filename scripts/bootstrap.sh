#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
dotnet --version
dotnet tool restore
dotnet restore AgentFletch.slnx --disable-parallel -m:1
