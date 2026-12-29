#!/usr/bin/env bash
set -euo pipefail
script="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/bootstrap.sh"
sandbox=$(mktemp -d)
trap 'rm -rf -- "$sandbox"' EXIT
cat > "$sandbox/dotnet" <<'MOCK'
#!/usr/bin/env bash
case "$*" in
  --version) stage=sdk ;;
  'tool restore') stage=tools ;;
  'restore AgentFletch.slnx --disable-parallel -m:1') stage=solution ;;
  *) exit 90 ;;
esac
echo "$stage" >> calls
echo private-output
echo private-diagnostic >&2
if [[ $stage == "$FAIL_AT" ]]; then exit 42; fi
MOCK
chmod +x "$sandbox/dotnet"
mkdir "$sandbox/scripts"
cp "$script" "$sandbox/scripts/"
cd "$sandbox/scripts"
expected='AF_BOOTSTRAP workspace start'
calls=''
for stage in sdk tools solution complete; do
  : > ../calls
  status=0
  actual=$(env -u CI -u AGENTFLETCH_PRIVATE_DIAGNOSTICS FAIL_AT="$stage" PATH="$sandbox:$PATH" bash bootstrap.sh 2>&1) || status=$?
  if [[ $stage == complete ]]; then
    [[ $status == 0 && $actual == "$expected"$'\nAF_BOOTSTRAP complete' ]]
  else
    expected+=$'\n'"AF_BOOTSTRAP $stage start"
    calls+=" $stage"
    [[ $status == 42 && $actual == "$expected"$'\n'"AF_BOOTSTRAP $stage failed 42" ]]
  fi
  [[ " $(paste -sd ' ' ../calls)" == "$calls" ]]
done
echo 'Bootstrap stage checks passed'
