using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Quartz;

[assembly: InternalsVisibleTo("AgentFletch.IntegrationTests")]
[assembly: InternalsVisibleTo("AgentFletch.Web")]

namespace AgentFletch.Scheduling.Timers;

// One trusted host, local disk, private directory. Never infer bootstrap
// from a missing table. A failed bootstrap leaves a file requiring review.
internal sealed class TimerStore : IAsyncDisposable
{
    private readonly FileStream _lease;
    private readonly ServiceProvider _services;
    internal IScheduler Scheduler { get; private set; } = null!;

    private TimerStore(FileStream lease, ServiceProvider services)
    {
        _lease = lease;
        _services = services;
    }

    internal static async Task<TimerStore> OpenAsync(string directory, bool create, Projection projection,
        TimeProvider clock, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(directory) ||
            Path.GetFullPath(directory) != directory) throw new ArgumentException("Private absolute Linux path required.");
        const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (File.GetUnixFileMode(directory) != (file | UnixFileMode.UserExecute) ||
            new DirectoryInfo(directory).LinkTarget != null) throw new InvalidOperationException("Private timer directory required.");
        var path = Path.Combine(directory, "timers.sqlite");
        var lockPath = path + ".lock";
        if (new FileInfo(lockPath).LinkTarget != null || new FileInfo(path).LinkTarget != null)
            throw new InvalidOperationException("Unexpected link.");
        var lease = new FileStream(lockPath, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = file
        });
        TimerStore? store = null;
        try
        {
            if (create)
                using (new FileStream(path, new FileStreamOptions
                { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = file })) { }
            if (File.GetUnixFileMode(path) != file) throw new InvalidOperationException("Private timer file required.");
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();
            if (!create) Validate(connection);
            var services = new ServiceCollection();
            services.AddSingleton(projection);
            services.AddQuartz(q =>
            {
                q.UseTimeProvider(clock);
                q.UseDefaultThreadPool(1);
                q.UsePersistentStore(s =>
                {
                    s.UseSqlite(SqliteFactory.Instance, connection);
                    s.ConfigureStore(o => o.SchemaProvisioning = create ? SchemaProvisioning.CreateIfMissing : SchemaProvisioning.Validate);
                });
            });
            store = new TimerStore(lease, services.BuildServiceProvider());
            store.Scheduler = await store._services.GetRequiredService<ISchedulerFactory>().GetScheduler(token);
            Validate(connection);
            await projection.InitializeAsync(store.Scheduler, token);
            return store;
        }
        catch
        {
            if (store != null) await store.DisposeAsync();
            else lease.Dispose();
            throw;
        }
    }

    private static void Validate(string connection)
    {
        using var db = new SqliteConnection(connection);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY name";
        var schema = new StringBuilder();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) schema.Append(rows.GetString(0)).Append('\n');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.ToString())));
        if (hash != "17849F034131C3BF132641FCF423A8F0368423074571D5F1E3B83F170B64F0D3") throw new InvalidDataException("Unknown Quartz schema.");
        // Only the pinned one-shot job can ever be loaded from this file.
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM QRTZ_JOB_DETAILS WHERE JOB_CLASS_NAME <> $type OR length(JOB_DATA)>0)
                OR EXISTS(SELECT 1 FROM QRTZ_TRIGGERS WHERE TRIGGER_TYPE <> 'SIMPLE'
                    OR length(JOB_DATA)>0 OR CALENDAR_NAME IS NOT NULL)
                OR EXISTS(SELECT 1 FROM QRTZ_SIMPLE_TRIGGERS WHERE REPEAT_COUNT <> 0)
                OR EXISTS(SELECT 1 FROM QRTZ_CALENDARS)
                OR EXISTS(SELECT 1 FROM QRTZ_BLOB_TRIGGERS)
            """;
        command.Parameters.AddWithValue("$type", $"{typeof(Pulse).FullName}, {typeof(Pulse).Assembly.GetName().Name}");
        if (command.ExecuteScalar() is not 0L) throw new InvalidDataException("Unexpected timer payload.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Scheduler != null) await Scheduler.Shutdown(true);
            await _services.DisposeAsync();
        }
        finally { _lease.Dispose(); }
    }
}
