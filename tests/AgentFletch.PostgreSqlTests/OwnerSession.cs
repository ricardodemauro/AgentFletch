using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

internal sealed record OwnerEntry(long Sequence, Guid Installation, Guid Nonce, Guid RunId, bool Inspection);

// Single private cluster fixture. One unpooled, already-open connection, one caller at a time.
// A dirty journal never authorizes another active owner, even if the session lock disappeared.
internal sealed class OwnerSession : IAsyncDisposable
{
    private readonly Probe _db;
    private readonly FileStream _local;
    private readonly OwnerEntry _entry;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1);
    internal Guid RunId => _entry.RunId;
    internal CancellationToken Stopped => _stop.Token;

    private OwnerSession(Probe db, FileStream local, OwnerEntry entry)
        => (_db, _local, _entry) = (db, local, entry);

    internal static Task<bool> TryDatabaseLockAsync(Probe db) =>
        db.Database.SqlQueryRaw<bool>("""SELECT pg_try_advisory_lock(811, 41) AS "Value" """).SingleAsync();

    private static Task<OwnerEntry?> LatestAsync(Probe db) =>
        db.Set<OwnerEntry>().AsNoTracking().OrderByDescending(x => x.Sequence).FirstOrDefaultAsync();

    internal static async Task<OwnerSession> AcquireAsync(Bootstrap store, string stamp, string root,
        OwnerEntry? inspect = null)
    {
        var db = await store.OpenAsync(stamp);
        FileStream? local = null;
        try
        {
            local = new FileStream(Path.Join(root, "installation"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var id = new byte[16];
            local.ReadExactly(id);
            var installation = new Guid(id);
            if (installation == Guid.Empty || local.Length != id.Length || !await TryDatabaseLockAsync(db))
                throw new InvalidOperationException("Exclusive ownership required.");
            await using var tx = await OwnershipProbe.EnterAsync(db);
            var previous = await LatestAsync(db);
            if (previous != inspect || previous != null && (previous.Inspection || previous.Installation != installation))
                throw new InvalidOperationException("Explicit review of the exact interrupted owner required.");
            var entry = new OwnerEntry(checked((previous?.Sequence ?? 0) + 1), installation, Guid.NewGuid(),
                previous?.RunId ?? Guid.NewGuid(), previous != null);
            if (previous != null)
            {
                // This acceptance fixture owns exactly one run pinned in its journal.
                var held = await db.ToolInvocations.Where(i => i.RunId == previous.RunId && i.CallId == "one" &&
                    i.Status == InvocationStatus.Executing && i.Result == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.Status, InvocationStatus.Uncertain));
                if (held != 1) throw new InvalidOperationException("Expected one unresolved execution.");
            }
            db.Add(entry);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            db.ChangeTracker.Clear();
            return new OwnerSession(db, local, entry);
        }
        catch
        {
            try { await db.DisposeAsync(); }
            finally { local?.Dispose(); }
            throw;
        }
    }

    private async Task ValidateAsync()
    {
        // Two integer advisory keys use objsubid 2. Never reacquire a missing lock.
        if (!await _db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS(SELECT FROM pg_locks l
             WHERE l.locktype = 'advisory' AND l.granted AND l.mode = 'ExclusiveLock'
               AND l.pid = pg_backend_pid() AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
               AND l.classid = 811 AND l.objid = 41 AND l.objsubid = 2) AS "Value"
            """).SingleAsync() || await LatestAsync(_db) != _entry)
            throw new InvalidOperationException("Owner changed.");
    }

    internal async Task WriteAsync(Func<Probe, Task> change)
    {
        await _gate.WaitAsync();
        try
        {
            if (_stop.IsCancellationRequested || _entry.Inspection)
                throw new InvalidOperationException("Admission unavailable.");
            await using var tx = await OwnershipProbe.EnterAsync(_db);
            await ValidateAsync();
            await change(_db);
            await _db.SaveChangesAsync();
            await ValidateAsync();
            await tx.CommitAsync();
            _db.ChangeTracker.Clear();
        }
        catch
        {
            _stop.Cancel();
            throw;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _gate.WaitAsync();
        try { await _db.DisposeAsync(); }
        finally
        {
            _local.Dispose();
            _gate.Release();
            _stop.Dispose();
        }
    }
}
