#!/bin/bash
# Private, offline Linux candidate from a trusted commit. No publication or trust changes.
set -euo pipefail
umask 077
unset CDPATH TAR_OPTIONS GZIP
fail() { echo "$1" >&2; exit 1; }
[[ $# == 1 && $OSTYPE == linux* && $(uname -m) == x86_64 && $EUID != 0 ]] ||
    fail 'Usage on Linux x64 as a normal user: bash scripts/private-demo.sh NEW_PRIVATE_DIRECTORY'
out=$(realpath -m -s -- "$1")
[[ ! -e "$out" && ! -L "$out" && -d $(dirname -- "$out") ]] || fail 'Choose a new folder under an existing private directory.'
cd "$(dirname -- "$0")/.."
commit=$(git rev-parse --verify HEAD)
epoch=$(git show -s --format=%ct "$commit")
name="AgentFletch-${commit:0:8}-linux-x64.tar.gz"
[[ $HOME == /* && -O $HOME && -d $HOME ]] || fail 'Use a trusted local home owned by this user.'
work=$(mktemp -d -- "$HOME/agentfletch.XXXXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
src="$work/src"
app="$work/demo"
mkdir "$src" "$work/home"
# Stop MSBuild's upward search before it can import unrelated targets.
printf '<Project />\n' > "$work/Directory.Build.targets"
git archive "$commit" | tar -x -C "$src"

# Keep developer settings, keys and local state out of the build. Cache misses must fail.
clean=(env -i PATH="$PATH" HOME="$work/home" LC_ALL=C.UTF-8
       DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
       DOTNET_GENERATE_ASPNET_CERTIFICATE=false NG_CLI_ANALYTICS=false
       NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
       npm_config_offline=true npm_config_update_notifier=false
       npm_config_cache="${npm_config_cache:-$HOME/.npm}")
cd "$src"
[[ $("${clean[@]}" dotnet --version) == 10.0.405 && $("${clean[@]}" node --version) == v24.22.3 ]] ||
    fail 'Use .NET SDK 10.0.405 and Node 24.22.3. See docs/local-candidate.md.'
(cd web/Client && "${clean[@]}" npm ci --offline --ignore-scripts && "${clean[@]}" npm run build)
"${clean[@]}" dotnet restore web/Host --locked-mode --source "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -warnaserror
"${clean[@]}" dotnet publish web/Host -c Release --no-restore --self-contained false -warnaserror \
    -p:SourceRevisionId="$commit" -p:PathMap="$src=/_/" -o "$app"
cp docs/first-tester.md "$app/FIRST-TESTER.md"
printf '%s\n' "$commit" > "$app/COMMIT"

"${clean[@]}" python3 -I - "$app" "$work" <<'PY'
import os, sys
from pathlib import Path
sys.path.insert(0, str(Path('web/tests').resolve()))
from published import verify_notices

app = Path(sys.argv[1])
verify_notices(app)
assert os.access(app/'start-demo', os.X_OK)
for path in app.rglob('*'):
    assert not path.is_symlink() and not path.name.startswith('.')
    if path.is_dir():
        continue
    assert path.is_file() and path.suffix.lower() not in {
        '.key', '.pem', '.pfx', '.db', '.sqlite', '.usage', '.log', '.env'}
    content = path.read_bytes()
    assert not any(marker in content for marker in (
        os.fsencode(sys.argv[2]), os.fsencode(os.environ['NUGET_PACKAGES']),
        b'-----BEGIN PRIVATE KEY-----', b'-----BEGIN RSA PRIVATE KEY-----'))
PY

cd "$work"
rm -rf -- "$src"
tar --format=gnu --sort=name --mtime="@$epoch" --owner=0 --group=0 --numeric-owner -C "$app" -cf - . |
    gzip -n > "$work/$name"
mkdir -- "$out"
cd "$out"
cp "$work/$name" .
sha256sum "$name" > SHA256SUMS
sha256sum -c SHA256SUMS
echo "Private candidate $commit"
