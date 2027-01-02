using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

internal sealed class EpochRow
{
    public int Id { get; init; }
    public long Epoch { get; set; }
    public bool Dirty { get; set; }
}

// The dedicated unpooled session owns both the advisory lock and the writes.
// No reconnect, lease renewal, time-based takeover or clean bit on disposal.
internal sealed class HostFence(Probe session) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _lost = new();
    private long _epoch;
    private int _started;
    internal CancellationToken Lost => _lost.Token;

    internal async Task StartAsync(long? recoverEpoch, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || Lost.IsCancellationRequested) throw new InvalidOperationException();
        await using var tx = await OwnershipProbe.EnterAsync(session);
        var record = await session.Set<EpochRow>().SingleAsync(token);
        if (record.Dirty != recoverEpoch.HasValue || (recoverEpoch.HasValue && record.Epoch != recoverEpoch))
            throw new InvalidOperationException("Explicit recovery of the observed host epoch required.");
        if (!await session.Database.SqlQueryRaw<bool>(
            """SELECT pg_try_advisory_lock(702315) AS "Value" """).SingleAsync(token))
            throw new InvalidOperationException("Host in use.");
        record.Dirty = true;
        record.Epoch = checked(record.Epoch + 1);
        await session.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        _epoch = record.Epoch;
        session.ChangeTracker.Clear();
    }

    private async Task CheckAsync(CancellationToken token)
    {
        if (_epoch == 0 || Lost.IsCancellationRequested ||
            !await session.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT FROM pg_locks WHERE pid = pg_backend_pid()
                    AND locktype = 'advisory' AND classid = 0 AND objid = 702315 AND objsubid = 1 AND granted) AS "Value"
                """).SingleAsync(token))
            throw new InvalidOperationException("Lost host session.");
        await RequireEpochAsync(session, _epoch, token);
    }

    internal static async Task RequireEpochAsync(Probe db, long epoch, CancellationToken token)
    {
        if (!await db.Set<EpochRow>().AnyAsync(x => x.Id == 1 && x.Dirty && x.Epoch == epoch, token))
            throw new InvalidOperationException("Stale host epoch.");
    }

    internal async Task MonitorAsync(CancellationToken token)
    {
        Task cancellation = Task.CompletedTask;
        try
        {
            while (!Lost.IsCancellationRequested)
            {
                await _gate.WaitAsync(token);
                try { await CheckAsync(token); }
                catch
                {
                    cancellation = _lost.CancelAsync();
                    throw;
                }
                finally { _gate.Release(); }
                await Task.Delay(100, token);
            }
        }
        catch (NpgsqlException error) when (error.IsTransient) { }
        catch (InvalidOperationException error) when (error.InnerException is NpgsqlException { IsTransient: true }) { }
        finally { await _lost.CancelAsync(); await cancellation; }
        token.ThrowIfCancellationRequested();
    }

    internal async ValueTask<bool> WriteAsync(Func<Probe, CancellationToken, Task<bool>> write, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        var failed = true;
        try
        {
            Lost.ThrowIfCancellationRequested();
            await using var tx = await OwnershipProbe.EnterAsync(session);
            await CheckAsync(token);
            var accepted = await write(session, token);
            if (accepted)
            {
                await CheckAsync(token);
                await tx.CommitAsync(token);
            }
            session.ChangeTracker.Clear();
            failed = false;
            return accepted;
        }
        finally
        {
            var cancellation = failed ? _lost.CancelAsync() : Task.CompletedTask;
            _gate.Release();
            await cancellation;
        }
    }

    public void Dispose()
    {
        _lost.Cancel();
        _lost.Dispose();
        _gate.Dispose();
    }
}
