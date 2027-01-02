using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore : IAgentRevisionStore
{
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
        return await RevisionLedger.Current(db, id, token);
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
        return await RevisionLedger.CreateAsync(db, name, instructions, profileId, selection, token);
    }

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
        var next = await RevisionLedger.AppendAsync(db, id, expected, name, instructions, archive, selection, token, profileId);
        await transaction.CommitAsync(token);
        return next;
    }

    private static ValueTask RequireCurrentAsync(ConversationDb db, string binding, CancellationToken token) =>
        RevisionLedger.RequireCurrentAsync(db, binding, token);
}
