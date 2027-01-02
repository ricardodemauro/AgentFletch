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
osuser=$(id -un)
[[ $osuser =~ ^[a-z_][a-z0-9_-]*$ ]]
root=$(mktemp -d /tmp/agentfletch-pg.XXXXXXXXXX)
clean=(env -i PATH=/usr/bin:/bin HOME="$root" LC_ALL=C.UTF-8)
"${clean[@]}" "$bin/initdb" -D "$root/data" -U bootstrap --auth-local=peer --auth-host=reject --encoding=UTF8 --no-locale
cat >> "$root/data/postgresql.conf" <<CONF
listen_addresses = ''
unix_socket_directories = '$root'
unix_socket_permissions = 0700
port = 55432
CONF
echo 'local all all peer map=fixture' > "$root/data/pg_hba.conf"
for role in bootstrap af_ddl af_app; do
    echo "fixture $osuser $role" >> "$root/data/pg_ident.conf"
done
control() { "${clean[@]}" "$bin/pg_ctl" -D "$root/data" -l "$root/server.log" -w -t 30 "$@"; }
trap 'control stop -m fast' EXIT
control start
admin() { "${clean[@]}" "$bin/psql" -XAtw -h "$root" -p 55432 -U bootstrap -v ON_ERROR_STOP=1 "$@"; }
admin -d postgres <<'SQL'
CREATE ROLE af_ddl LOGIN;
CREATE ROLE af_app LOGIN;
CREATE DATABASE fletch;
REVOKE ALL ON DATABASE fletch FROM PUBLIC;
GRANT CONNECT ON DATABASE fletch TO af_app, af_ddl;
GRANT CREATE ON DATABASE fletch TO af_ddl;
SQL
admin -d fletch -c 'GRANT EXECUTE ON FUNCTION pg_control_system() TO af_ddl, af_app'
system=$(admin -d fletch -c 'SELECT system_identifier FROM pg_control_system()')
exercise() {
    AGENTFLETCH_TEST_CLUSTER="$root" AGENTFLETCH_TEST_SYSTEM="$system" AGENTFLETCH_TEST_MODE="$1" AGENTFLETCH_TEST_STAMP="${2:-}" \
        dotnet test --project tests/AgentFletch.PostgreSqlTests --no-build
}
exercise provision
[[ -s $root/stamp ]]
control restart -m fast
exercise reopen "$(< "$root/stamp")"
result=$(admin -d fletch -c 'SELECT count(*) FROM af."Runs" r JOIN af."Threads" t ON r."Id" = t."ActiveRunId" AND r."ThreadId" = t."Id" WHERE t."Revision" = 1')
[[ $result == 1 ]]
