#!/bin/bash
# Run only in a disposable Linux environment. Private peer socket and mutual TLS on IPv4 loopback only.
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
# Two independent processes contend for one observed idle thread. No build or shared test output.
compete() {
    AGENTFLETCH_TEST_CLUSTER="$root" AGENTFLETCH_TEST_SYSTEM="$system" AGENTFLETCH_TEST_MODE=compete \
        AGENTFLETCH_TEST_STAMP="$(< "$root/stamp")" \
        dotnet tests/AgentFletch.PostgreSqlTests/bin/Debug/net10.0/AgentFletch.PostgreSqlTests.dll
}
compete & left=$!
compete & right=$!
failed=0
wait "$left" || failed=1
wait "$right" || failed=1
[[ $failed == 0 ]]
# Coordination only, outside af. A deferred constraint makes COMMIT wait without
# changing application constraints or sending any protocol bytes through a relay.
admin -d fletch <<'SQL'
CREATE SCHEMA coordination;
CREATE TABLE coordination.parent(id integer PRIMARY KEY);
CREATE TABLE coordination.waiter(id integer REFERENCES coordination.parent(id) DEFERRABLE INITIALLY DEFERRED);
INSERT INTO coordination.parent VALUES (1), (2);
GRANT USAGE ON SCHEMA coordination TO af_app;
GRANT SELECT, UPDATE ON coordination.parent TO af_app;
GRANT INSERT ON coordination.waiter TO af_app;
SQL
AGENTFLETCH_TEST_CLUSTER="$root" AGENTFLETCH_TEST_SYSTEM="$system" AGENTFLETCH_TEST_STAMP="$(< "$root/stamp")" \
    python3 tests/AgentFletch.PostgreSqlTests/commit-window.py "$bin/psql"
# Stop the private cluster while a live owner holds an uncommitted checkpoint.
owner() {
    AGENTFLETCH_TEST_CLUSTER="$root" AGENTFLETCH_TEST_SYSTEM="$system" AGENTFLETCH_TEST_MODE="$1" \
        AGENTFLETCH_TEST_STAMP="$(< "$root/stamp")" \
        dotnet tests/AgentFletch.PostgreSqlTests/bin/Debug/net10.0/AgentFletch.PostgreSqlTests.dll
}
TMPDIR="$root" dotnet tests/AgentFletch.TaskFixture/bin/Debug/net10.0/AgentFletch.TaskFixture.dll \
    --synthetic-deliveries > "$root/deliveries.json"
owner seed-deliveries
owner hold & holder=$!
for tick in {1..300}; do
    [[ -f $root/staged ]] && break
    kill -0 "$holder"
    sleep 0.1
done
[[ -f $root/staged ]]
owner contend
control restart -m fast
owner orphan
touch "$root/disconnected"
wait "$holder"
owner inspect
# Separate, one-day test identities. No trust store changes or production certificates.
ca() {
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=$1" \
        -addext 'basicConstraints=critical,CA:TRUE' -keyout "$root/$1.key" -out "$root/$1.crt" 2>/dev/null
}
leaf() {
    openssl req -newkey rsa:2048 -nodes -subj "/CN=$1" -keyout "$root/$1.key" -out "$root/$1.csr" 2>/dev/null
    openssl x509 -req -days 1 -in "$root/$1.csr" -out "$root/$1.crt" \
        -CA "$root/fixture.crt" -CAkey "$root/fixture.key" -CAcreateserial -extfile <(printf '%s\n' "$2")
}
ca fixture
ca unrelated
leaf af_app extendedKeyUsage=clientAuth
leaf stranger extendedKeyUsage=clientAuth
leaf mismatch $'extendedKeyUsage=serverAuth\nsubjectAltName=DNS:wrong.invalid'
leaf server $'extendedKeyUsage=serverAuth\nsubjectAltName=IP:127.0.0.1'
echo 'hostssl fletch af_app 127.0.0.1/32 cert' >> "$root/data/pg_hba.conf"
cat >> "$root/data/postgresql.conf" <<CONF
listen_addresses = '127.0.0.1'
ssl = on
ssl_min_protocol_version = 'TLSv1.2'
ssl_ca_file = '$root/fixture.crt'
CONF
for identity in mismatch server; do
    cat >> "$root/data/postgresql.conf" <<CONF
ssl_cert_file = '$root/$identity.crt'
ssl_key_file = '$root/$identity.key'
CONF
    control restart -m fast
    exercise "$identity" "$(< "$root/stamp")"
done
owner proof
owner read-deliveries
owner check-hold
exercise reopen "$(< "$root/stamp")"
result=$(admin -d fletch -c 'SELECT count(*) FROM af."Runs" r JOIN af."Threads" t ON r."Id" = t."ActiveRunId" AND r."ThreadId" = t."Id" WHERE t."Revision" = 1 AND t."AgentId" NOT IN ($$QueueProbe$$, $$CommitProbe$$)')
[[ $result == 1 ]]
