using System.Data.Common;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentFletch.TaskFixture;

// Inject after SQLite has committed, then pause the fresh writer barrier.
public sealed class LostResponse : DbTransactionInterceptor
{
    public string? Target { get; set; }
    public bool FailRead { get; set; }
    public bool FailNextBarrier { get; set; }
    public Func<Task>? Advance { get; set; }
    public int Proofs { get; private set; }
    private bool _lost;

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (Target == null || eventData.Context is not ConversationDb db ||
            db.TaskCommits.Local.SingleOrDefault() is not { } stamp)
            return;
        var kind = stamp.Kind == "Checkpoint" && db.ToolInvocations.Local.Any(i => i.Status == InvocationStatus.Succeeded)
            ? "Pair" : stamp.Kind;
        if (Target != kind)
            return;
        Target = null;
        _lost = true;
        throw new IOException("Commit response lost.");
    }

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (FailNextBarrier)
        {
            FailNextBarrier = false;
            throw new IOException("Retry proof unavailable.");
        }
        if (_lost)
        {
            _lost = false;
            Proofs++;
            if (Advance != null)
                await Advance();
            if (FailRead)
                throw new IOException("Proof unavailable.");
        }
        return result;
    }
}
