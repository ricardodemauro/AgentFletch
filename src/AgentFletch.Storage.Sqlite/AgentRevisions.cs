using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

internal sealed partial class ConversationDb
{
    public DbSet<AgentRevision> AgentRevisions => Set<AgentRevision>();

    private static void ConfigureRevisions(ModelBuilder model)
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
}

public sealed partial class SqliteAgentStore : IAgentRevisionStore
{
    private static Task<AgentRevision?> Current(ConversationDb db, Guid id, CancellationToken token) =>
        db.AgentRevisions.AsNoTracking().Where(r => r.Id == id).OrderByDescending(r => r.Revision)
            .FirstOrDefaultAsync(token);

    public async ValueTask<IReadOnlyList<AgentRevision>> ActiveAgentsAsync(CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.AgentRevisions.AsNoTracking().Where(r => !r.Archived &&
            !db.AgentRevisions.Any(s => s.Id == r.Id && s.Revision > r.Revision))
            .OrderBy(r => r.Id).ToListAsync(token);
    }

    public async ValueTask<AgentRevision?> CurrentAgentAsync(Guid id, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await Current(db, id, token);
    }

    public async ValueTask<AgentRevision?> ReadAgentAsync(string binding, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        return await db.AgentRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Binding == binding, token);
    }

    public ValueTask<AgentRevision> CreateAgentAsync(string name, string instructions, string profileId, CancellationToken token) =>
        CreateAgentAsync(name, instructions, profileId, null, token);

    public async ValueTask<AgentRevision> CreateAgentAsync(string name, string instructions, string profileId,
        AgentReadScope? selection, CancellationToken token)
    {
        using var db = new ConversationDb(_options);
        var first = new AgentRevision(Guid.NewGuid(), 1, NewBinding(), name, instructions, profileId, false, selection?.Encode());
        db.AgentRevisions.Add(first);
        await db.SaveChangesAsync(token);
        return first;
    }

    private static string NewBinding() => AgentRevision.Prefix + Guid.NewGuid().ToString("N");

    public ValueTask<AgentRevision> ReviseAgentAsync(Guid id, string expectedBinding, string name, string instructions,
        CancellationToken token) => AppendAsync(id, expectedBinding, name, instructions, false, null, token);

    public ValueTask<AgentRevision> ArchiveAgentAsync(Guid id, string expectedBinding, CancellationToken token) =>
        AppendAsync(id, expectedBinding, "", "", true, null, token);

    /// <summary>Replace the entire selection after explicit owner review. A null selection removes access.</summary>
    public ValueTask<AgentRevision> ReviseAccessAsync(Guid id, string expectedBinding, string name, string instructions,
        AgentReadScope? selection, CancellationToken token) =>
        AppendAsync(id, expectedBinding, name, instructions, false, selection, token);

    /// <summary>Explicit profile switch on a tool-free revision only. Never inherit reader selection.</summary>
    public ValueTask<AgentRevision> ReviseModelAsync(Guid id, string expectedBinding, string name, string instructions,
        string profileId, CancellationToken token) =>
        AppendAsync(id, expectedBinding, name, instructions, false, null, token, profileId);

    private async ValueTask<AgentRevision> AppendAsync(Guid id, string expected, string name, string instructions,
        bool archive, AgentReadScope? selection, CancellationToken token, string? profileId = null)
    {
        using var db = new ConversationDb(_options);
        using var transaction = await db.Database.BeginTransactionAsync(token);
        var current = await Current(db, id, token);
        if (current == null || current.Archived || current.Binding != expected || profileId != null && current.ReadScope != null)
            throw new InvalidOperationException("Agent revision unavailable.");
        var next = new AgentRevision(id, checked(current.Revision + 1), NewBinding(),
            archive ? current.Name : name, archive ? current.Instructions : instructions, profileId ?? current.ProfileId, archive,
            archive ? current.Selection : selection?.Encode());
        db.AgentRevisions.Add(next);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return next;
    }

    private static async ValueTask RequireCurrentAsync(ConversationDb db, string binding, CancellationToken token)
    {
        if (!binding.StartsWith(AgentRevision.Prefix, StringComparison.Ordinal)) return;
        if (!await db.AgentRevisions.AnyAsync(r => r.Binding == binding && !r.Archived &&
            !db.AgentRevisions.Any(s => s.Id == r.Id && s.Revision > r.Revision), token))
            throw new InvalidOperationException("Agent revision unavailable.");
    }
}
