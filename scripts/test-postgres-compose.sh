#!/usr/bin/env bash
# Disposable CI engine only. No existing project, password, volume or real data.
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
private=$(mktemp -d)
export AF_PG_PASSWORD_FILE="$private/password"
openssl rand -hex 32 > "$AF_PG_PASSWORD_FILE"
project="fletch-db-$(openssl rand -hex 12)"
db() { docker compose -p "$project" -f compose.postgres.yaml --profile database "$@"; }
query() {
    db exec -T postgres sh -ec 'export PGPASSWORD="$(cat /run/secrets/bootstrap)"
        exec psql -XAtw -U af_bootstrap -d fletch -v ON_ERROR_STOP=1'
}
check() {
    local id
    id=$(db ps -q postgres)
    [[ -n "$id" ]]
    docker inspect "$id" | python3 -c '
import json,sys
c, = json.load(sys.stdin)
assert not c["HostConfig"]["PortBindings"]
assert not c["HostConfig"]["Privileged"]
assert not any(x.startswith("POSTGRES_PASSWORD=") for x in c["Config"]["Env"])
assert [m["Name"] for m in c["Mounts"] if m["Type"]=="volume" and m["Destination"]=="/var/lib/postgresql"] == [sys.argv[1]+"_pgdata"]
' "$project"
    [[ $(docker network inspect "$project"_private --format '{{.Internal}}') == true ]]
    [[ $(query <<<"SELECT current_setting('listen_addresses') = '' AND current_setting('data_directory') = '/var/lib/postgresql/18/docker' AND current_setting('server_version_num')::integer = 180007") == t ]]
}
trap 'db stop' EXIT
db config --quiet
db up --wait --wait-timeout 100
check
first=$(db ps -q postgres)
query <<'SQL'
SET ROLE af_ddl;
CREATE SCHEMA smoke;
CREATE TABLE smoke.marker(id integer PRIMARY KEY);
INSERT INTO smoke.marker VALUES (42);
GRANT USAGE ON SCHEMA smoke TO af_app;
GRANT SELECT ON smoke.marker TO af_app;
SQL
db stop
db up --force-recreate --wait --wait-timeout 100
check
[[ "$first" != "$(db ps -q postgres)" ]]
[[ $(query <<'SQL'
SET ROLE af_app;
SELECT count(*) FROM smoke.marker WHERE id=42
  AND NOT has_database_privilege(current_user, 'fletch', 'CREATE,TEMP')
  AND NOT has_schema_privilege(current_user, 'smoke', 'CREATE')
  AND NOT has_table_privilege(current_user, 'smoke.marker', 'INSERT,UPDATE,DELETE');
SQL
) == $'SET\n1' ]]
echo 'PostgreSQL 18.7 private socket, role restrictions and named volume recreation passed.'
mkdir -m 700 "$private/backup"
bash scripts/postgres-snapshot.sh backup "$project" "$private/backup"
project="$project-restored"
bash scripts/postgres-snapshot.sh restore "$project" "$private/backup"
if bash scripts/postgres-snapshot.sh restore "$project" "$private/backup"; then
    echo 'Restore must reject occupied volumes.' >&2
    exit 1
fi
db up --wait --wait-timeout 100
check
[[ $(query <<<'SELECT id FROM smoke.marker') == 42 ]]
echo 'Stopped backup, occupied-volume refusal and isolated restore passed.'
