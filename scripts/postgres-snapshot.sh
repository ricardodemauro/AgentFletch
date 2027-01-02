#!/usr/bin/env bash
# Operator only. Trusted checkout, project, engine and private backup directory.
set -euo pipefail
umask 077
[[ $# == 3 && $2 =~ ^[a-z0-9][a-z0-9_-]*$ && $3 == /* && -d $3 && ! -L $3 && -O $3 && $(stat -c %a "$3") == 700 ]] ||
    { echo 'Usage: postgres-snapshot.sh backup|restore project /private/0700-directory' >&2; exit 2; }
project=$2
dir=$3
cd "$(dirname "$0")/.."
db() { docker compose -p "$project" -f compose.postgres.yaml --profile database "$@"; }
case "$1" in
    backup)
        [[ -z $(ls -A "$dir") ]]
        db stop
        set -C
        db run --rm --no-deps -T --entrypoint sh postgres -ec '
          cd /var/lib/postgresql
          test "$(cat 18/docker/PG_VERSION)" = 18
          test ! -e 18/docker/postmaster.pid
          tar -cf - 18' > "$dir/database.tar"
        (cd "$dir" && sha256sum database.tar > SHA256SUMS)
        ;;
    restore)
        (cd "$dir" && sha256sum database.tar | cmp - SHA256SUMS)
        db run --rm --no-deps -T --entrypoint sh postgres -ec '
          cd /var/lib/postgresql
          test -z "$(ls -A)"
          tar -xpf -
          test "$(cat 18/docker/PG_VERSION)" = 18
          test ! -e 18/docker/postmaster.pid' < "$dir/database.tar"
        ;;
    *) exit 2 ;;
esac
