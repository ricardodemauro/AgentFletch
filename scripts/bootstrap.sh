#!/usr/bin/env bash
set -euo pipefail

# A captured post-create can have a pseudo-terminal. Require explicit local opt-in.
bootstrap_stage() {
  local stage=$1 status
  shift
  printf 'AF_BOOTSTRAP %s start\n' "$stage" >&2
  if [[ ${AGENTFLETCH_PRIVATE_DIAGNOSTICS:-} == 1 && -t 2 && -z ${CI:-} ]]; then
    "$@" >&2 && return 0
  else
    "$@" >/dev/null 2>&1 && return 0
  fi
  status=$?
  printf 'AF_BOOTSTRAP %s failed %d\n' "$stage" "$status" >&2
  exit "$status"
}

bootstrap_stage workspace cd -- "$(dirname "${BASH_SOURCE[0]}")/.."
bootstrap_stage sdk dotnet --version
bootstrap_stage tools dotnet tool restore
bootstrap_stage solution dotnet restore AgentFletch.slnx --disable-parallel -m:1
printf 'AF_BOOTSTRAP complete\n' >&2
