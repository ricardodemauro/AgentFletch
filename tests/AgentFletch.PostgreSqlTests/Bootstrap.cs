using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentFletch.PostgreSqlTests.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

// Test-only. No caller-supplied connection strings, network hosts or fallback provider are accepted.
internal enum Transport { Socket, MutualTls, WrongCa, WrongClient }

internal sealed class Bootstrap(string socket, string cluster, Transport transport = Transport.Socket)
{
    internal string Connection(bool provision)
    {
        if (!Regex.IsMatch(socket, @"\A/tmp/agentfletch-pg\.[A-Za-z0-9]{10}\z") ||
            !Regex.IsMatch(cluster, @"\A[1-9][0-9]{0,19}\z"))
            throw new InvalidDataException("Invalid disposable cluster.");
        var options = new NpgsqlConnectionStringBuilder
        {
            Host = socket,
            Port = 55432,
            Database = "fletch",
            Username = provision ? "af_ddl" : "af_app",
            Passfile = "/dev/null",
            SearchPath = "pg_catalog",
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 10
        };
        if (transport != Transport.Socket)
        {
            if (provision || !Enum.IsDefined(transport)) throw new InvalidDataException("Socket provisioning only.");
            var client = transport == Transport.WrongClient ? "stranger" : "af_app";
            options.Host = "127.0.0.1";
            options.SslMode = SslMode.VerifyFull;
            options.GssEncryptionMode = GssEncryptionMode.Disable;
            options.RootCertificate = Path.Join(socket, transport == Transport.WrongCa ? "unrelated.crt" : "fixture.crt");
            options.SslCertificate = Path.Join(socket, client + ".crt");
            options.SslKey = Path.Join(socket, client + ".key");
        }
        return options.ConnectionString;
    }

    internal static string Script(Probe db) => db.GetService<IMigrator>()
        .GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions);

    internal async Task<Probe> ConnectAsync(bool provision)
    {
        var db = new Probe(Connection(provision));
        try
        {
            if (!OperatingSystem.IsLinux() || new DirectoryInfo(socket).LinkTarget != null ||
                File.GetUnixFileMode(socket) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw new InvalidDataException("Private socket required.");
            await db.Database.OpenConnectionAsync();
            var identity = await db.Database.SqlQueryRaw<string>("""
                SELECT c.system_identifier::text AS "Value"
                  FROM pg_control_system() c, pg_roles r
                 WHERE current_database() = 'fletch'
                   AND current_setting('server_version_num')::int / 10000 IN (16,18)
                   AND current_setting('server_encoding') = 'UTF8' AND NOT pg_is_in_recovery()
                   AND current_setting('transaction_read_only') = 'off'
                   AND current_setting('search_path') = 'pg_catalog'
                   AND session_user = current_user AND r.rolname = current_user
                   AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication)
                   AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = r.oid)
                   AND NOT has_database_privilege(current_database(), 'TEMP')
                   AND has_database_privilege(current_database(), 'CREATE') = (current_user = 'af_ddl')
                """).ToListAsync();
            if (identity is not [var id] || id != cluster)
                throw new InvalidDataException("Unexpected database identity.");
            var socketOnly = await db.Database.SqlQueryRaw<bool>("""
                SELECT inet_server_addr() IS NULL AS "Value"
                """).SingleAsync();
            if (socketOnly != (transport == Transport.Socket))
                throw new InvalidDataException("Unexpected transport.");
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal async Task<string> ProvisionAsync()
    {
        await using var db = await ConnectAsync(true);
        await using var tx = await db.Database.BeginTransactionAsync();
        // Unconditional creation is the exclusive empty-store gate, even for concurrent provisioners.
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA af");
        await db.Database.ExecuteSqlRawAsync(Script(db));
        await db.Database.ExecuteSqlRawAsync("""
            GRANT USAGE ON SCHEMA af TO af_app;
            GRANT SELECT, INSERT ON af."OwnerJournal", af."AgentRevisions" TO af_app;
            GRANT SELECT ON af."Tasks", af."FrozenPairs", af."Questions", af."Deliveries", af."Receipts", af."Answers" TO af_app;
            GRANT SELECT ON af."Migrations" TO af_app;
            GRANT SELECT, INSERT, UPDATE ON af."Threads", af."Runs" TO af_app;
            GRANT SELECT, INSERT ON af."Messages", af."ToolInvocations" TO af_app;
            GRANT SELECT, UPDATE ("Id") ON af."WriterBarrier" TO af_app;
            GRANT SELECT, INSERT ON af."TaskCommits", af."TaskMembers" TO af_app;
            GRANT SELECT, INSERT, UPDATE ON af."TaskRuns", af."TaskRoots" TO af_app;
            GRANT UPDATE ("Status", "StartedUtc") ON af."ToolInvocations" TO af_app;
            GRANT SELECT, INSERT, UPDATE ("State") ON af."QueuedInputs" TO af_app;
            GRANT SELECT ("ThreadId", "RunId") ON af."Handoffs" TO af_app;
            GRANT SELECT ("Id", "Owner", "ThreadId") ON af."Schedules" TO af_app;
            GRANT SELECT ("Schedule", "RunId", "Recorded", "AdmittedOccurrence", "Revision", "Version")
                ON af."ScheduleChanges" TO af_app;
            GRANT SELECT ("Id", "Schedule", "Revision", "State") ON af."Occurrences" TO af_app;
            """);
        var fingerprint = await InspectAsync(db);
        await tx.CommitAsync();
        return fingerprint;
    }

    internal async Task<Probe> OpenAsync(string fingerprint)
    {
        var db = await ConnectAsync(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            if (await InspectAsync(db) != fingerprint)
                throw new InvalidDataException("Database schema changed.");
            await tx.CommitAsync();
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    // Compare with a trusted out-of-database stamp from a fresh installation on this cluster.
    // Catalog output can change across server upgrades. Treat any difference as requiring review.
    internal static async Task<string> InspectAsync(Probe db)
    {
        var history = await db.Database.SqlQueryRaw<string>("""
            SELECT "MigrationId" AS "Value" FROM af."Migrations" ORDER BY "MigrationId"
            """).ToListAsync();
        if (history is not [Conversations.Id, History.Id, Ownership.Id, Revisions.Id, Owners.Id, Delivery.Id]) throw new InvalidDataException("Unexpected migration history.");
        var rows = await db.Database.SqlQueryRaw<string>("""
            WITH objects AS (SELECT * FROM pg_class WHERE relnamespace = 'af'::regnamespace),
            evidence AS (
              SELECT jsonb_build_array('schema', nspowner, nspacl) item FROM pg_namespace WHERE nspname = 'af'
              UNION ALL SELECT jsonb_build_array('relation', oid, relname, relkind, relowner, relacl,
                  relpersistence, relrowsecurity, relforcerowsecurity, relhasrules) FROM objects
              UNION ALL SELECT jsonb_build_array('column', attrelid, attnum, attname, atttypid, atttypmod,
                  attnotnull, attcollation, attidentity, attgenerated, attisdropped, attacl)
                  FROM pg_attribute WHERE attrelid IN (SELECT oid FROM objects) AND attnum > 0
              UNION ALL SELECT jsonb_build_array('default', adrelid, adnum, pg_get_expr(adbin, adrelid))
                  FROM pg_attrdef WHERE adrelid IN (SELECT oid FROM objects)
              UNION ALL SELECT jsonb_build_array('constraint', conrelid, conname, convalidated, pg_get_constraintdef(oid))
                  FROM pg_constraint WHERE connamespace = 'af'::regnamespace
              UNION ALL SELECT jsonb_build_array('index', indexrelid, indisvalid, indisready, pg_get_indexdef(indexrelid))
                  FROM pg_index WHERE indrelid IN (SELECT oid FROM objects)
              UNION ALL SELECT jsonb_build_array('trigger', tgrelid, tgenabled, pg_get_triggerdef(oid))
                  FROM pg_trigger WHERE tgrelid IN (SELECT oid FROM objects)
              UNION ALL SELECT jsonb_build_array('migration', "MigrationId", "ProductVersion") FROM af."Migrations"
            )
            SELECT item::text AS "Value" FROM evidence ORDER BY item::text COLLATE "C"
            """).ToListAsync();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows))));
    }
}
