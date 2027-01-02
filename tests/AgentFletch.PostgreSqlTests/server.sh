#!/bin/bash
# Run only in a disposable Linux environment. No system service or TCP listener.
set -euo pipefail
umask 077
[[ $EUID != 0 ]]
for version in 18 16; do
    bin=/usr/lib/postgresql/$version/bin
    [[ -x $bin/initdb ]] && break
done
"$bin/postgres" --version
root=$(mktemp -d /tmp/agentfletch-pg.XXXXXXXXXX)
clean=(env -i PATH=/usr/bin:/bin HOME="$root" LC_ALL=C.UTF-8)
"${clean[@]}" "$bin/initdb" -D "$root/data" --auth-local=peer --auth-host=reject --encoding=UTF8 --no-locale
cat >> "$root/data/postgresql.conf" <<CONF
listen_addresses = ''
unix_socket_directories = '$root'
unix_socket_permissions = 0700
port = 55432
CONF
control() { "${clean[@]}" "$bin/pg_ctl" -D "$root/data" -l "$root/server.log" -w -t 30 "$@"; }
trap 'control stop -m fast' EXIT
control start
AGENTFLETCH_TEST_CLUSTER="$root" dotnet test --project tests/AgentFletch.PostgreSqlTests --no-build
control restart -m fast
result=$("${clean[@]}" "$bin/psql" -XAtw -h "$root" -p 55432 -d postgres -v ON_ERROR_STOP=1 \
    -c 'SELECT count(*) FROM "Runs" r JOIN "Threads" t ON r."Id" = t."ActiveRunId" AND r."ThreadId" = t."Id" WHERE t."Revision" = 1')
[[ $result == 1 ]]
