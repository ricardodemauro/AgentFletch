using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

// Provider owns transaction admission and commit. All predicates and writes use that same context.
internal static class RevisionLedger
{
    internal static void ConfigureRevisions(ModelBuilder model)
    {
        var revision = model.Entity<AgentRevision>();
        revision.HasKey(r => new { r.Id, r.Revision });
        revision.HasIndex(r => r.Binding).IsUnique();
        revision.Property(r => r.Name);
        revision.Property(r => r.Instructions);
        revision.Property(r => r.ProfileId);
        revision.Property(r => r.Archived);
        revision.Property(r => r.Selection);
        revision.Ignore(r => r.ReadScope);
    }

    internal static Task<AgentRevision?> Current(ConversationModel db, Guid id, CancellationToken token) =>
        db.AgentRevisions.AsNoTracking().Where(r => r.Id == id).OrderByDescending(r => r.Revision)
            .FirstOrDefaultAsync(token);

    internal static async Task<AgentRevision> CreateAsync(ConversationModel db, string name, string instructions,
        string profileId, AgentReadScope? selection, CancellationToken token)
    {
        var first = new AgentRevision(Guid.NewGuid(), 1, NewBinding(), name, instructions, profileId, false, selection?.Encode());
        db.AgentRevisions.Add(first);
        await db.SaveChangesAsync(token);
        return first;
    }

    private static string NewBinding() => AgentRevision.Prefix + Guid.NewGuid().ToString("N");

    internal static async Task<AgentRevision> AppendAsync(ConversationModel db, Guid id, string expected, string name,
        string instructions, bool archive, AgentReadScope? selection, CancellationToken token, string? profileId = null)
    {
        RequireTransaction(db);
        var current = await Current(db, id, token);
        if (current == null || current.Archived || current.Binding != expected || profileId != null && current.ReadScope != null)
            throw new InvalidOperationException("Agent revision unavailable.");
        var next = new AgentRevision(id, checked(current.Revision + 1), NewBinding(),
            archive ? current.Name : name, archive ? current.Instructions : instructions, profileId ?? current.ProfileId, archive,
            archive ? current.Selection : selection?.Encode());
        db.AgentRevisions.Add(next);
        await db.SaveChangesAsync(token);
        return next;
    }

    internal static async Task<AgentThread> CreateThreadAsync(ConversationModel db, string agentId,
        bool marked, CancellationToken cancellationToken)
    {
        if (marked && agentId.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Ordinary chat required.");
        await RequireCurrentAsync(db, agentId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var row = new ThreadRow { Id = Guid.NewGuid(), AgentId = agentId, RootId = marked ? agentId : null, CreatedUtc = now, UpdatedUtc = now };
        db.Threads.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return row.Snapshot();
    }

    private static void RequireTransaction(ConversationModel db)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Writer transaction required.");
    }

    internal static async ValueTask RequireCurrentAsync(ConversationModel db, string binding, CancellationToken token)
    {
        if (!binding.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal)) return;
        RequireTransaction(db);
        if (!await db.AgentRevisions.AnyAsync(r => r.Binding == binding && !r.Archived &&
            !db.AgentRevisions.Any(s => s.Id == r.Id && s.Revision > r.Revision), token))
            throw new InvalidOperationException("Agent revision unavailable.");
    }
}
