# Optional PostgreSQL development database

**AgentFletch still uses SQLite.** This separate Compose project provisions a
local database for storage development only. There is no connection from the
[web app](docker.md), provider switch, migration or import. Its state and
identity volumes stay separate. Never give the app the bootstrap password.

Use a trusted Linux x64 Docker Engine and recent Compose v2 (2.24+ with
`configs.content` and `--wait`). Start in the checkout root. Keep the project
name stable. A different name creates a different volume. On first setup only,
generate a private secret outside the repository and save its location securely.

```bash
umask 077
private=$(mktemp -d "$HOME/.fletch-postgres.XXXXXXXX") || exit 1
export AF_PG_PASSWORD_FILE="$private/bootstrap"
openssl rand -hex 32 > "$AF_PG_PASSWORD_FILE" || exit 1
printf 'Keep this private directory: %s\n' "$private"
```

In later shells set `AF_PG_PASSWORD_FILE` to that same absolute filename.
Changing the file does not rotate an existing database password. An incorrect
secret will fail the health check. Never paste credentials into issues or logs.

```bash
db() { docker compose -p fletch-db -f compose.postgres.yaml --profile database "$@"; }
db config --quiet
db up --wait
db ps
db exec -T postgres sh -ec 'export PGPASSWORD="$(cat /run/secrets/bootstrap)"
  exec psql -XAtw -U af_bootstrap -d fletch -c "SHOW data_directory"'
db stop
db up --wait
```

The [official PostgreSQL image](https://github.com/docker-library/docs/tree/master/postgres#pgdata)
is pinned to 18.7 by digest. PostgreSQL 18 stores data under
`/var/lib/postgresql/18/docker`. The named volume **fletch-db_pgdata** mounts
at **/var/lib/postgresql**. There is no published port. TCP is disabled and
the bridge is internal. The bootstrap login is for private administration only.
The initialization transaction removes public access and creates two roles
without logins. Only `af_ddl` can create application schemas. `af_app` has
database connect permission and no application table grants. No application
credential is issued. The Docker administrator can access local secrets and data.

## Cold backup and isolated restore

Stop writers and the database. Treat the archive as sensitive. Use the same
image digest and preserve the corresponding secret separately. Keep the
original project stopped until you select the authoritative copy.

```bash
db stop || exit 1
backup=$(mktemp -d "$HOME/.fletch-snapshot.XXXXXXXX") || exit 1
db run --rm --no-deps -T --entrypoint sh postgres -ec '
  cd /var/lib/postgresql
  test -f 18/docker/PG_VERSION && test ! -e 18/docker/postmaster.pid
  tar -cf - 18' > "$backup/database.tar" || exit 1
(cd "$backup" && sha256sum database.tar > SHA256SUMS && sha256sum -c SHA256SUMS) || exit 1
restore() { docker compose -p fletch-db-restored -f compose.postgres.yaml --profile database "$@"; }
restore run --rm --no-deps -T --entrypoint sh postgres -ec '
  cd /var/lib/postgresql
  test -z "$(ls -A)"
  tar -xpf -' < "$backup/database.tar" || exit 1
restore up --wait
restore ps
restore stop
```

Use only your own verified archive. Check a known record before relying on
the restore. Stop rather than overwrite an occupied destination. Never remove
volumes during normal teardown or point a different major version at this one.

## Application gate

[ADR 0011](adr/0011-postgresql.md) requires explicit provisioning and selection,
verified identity and schema, separate least-privilege credentials, fenced
ownership and recovery. Test the selected database directly for the persisted
HTTPS pairing and WSS chat journey, distinct runs, schedules, history, grant
revocation and uncertain effects across restart and matched restore. Require
no replay, no automatic migration and no fallback before enabling the host.
The [Compose smoke check](../scripts/test-postgres-compose.sh) covers the
database and volume only.
