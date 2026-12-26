using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    private static async Task MarkQueueAsync<T>(ConversationDb db, Guid thread, string kind, T change, CancellationToken token)
    {
        var member = await db.TaskMembers.SingleOrDefaultAsync(x => x.Thread == thread, token);
        if (member == null)
            return;
        if (member.Root != thread)
            throw new InvalidOperationException("No child input.");
        await MarkAsync(db, thread, kind, change, token);
    }

    private static async Task MarkAsync<T>(ConversationDb db, Guid root, string kind, T change, CancellationToken token,
        Guid? run = null, long? revision = null)
    {
        var header = await db.TaskRoots.SingleAsync(x => x.Root == root, token);
        var operation = Guid.NewGuid();
        header.ChangeSequence = checked(header.ChangeSequence + 1);
        db.TaskCommits.Add(new StampRow
        {
            Operation = operation,
            Root = root,
            Kind = kind,
            Run = run,
            Revision = revision,
            Version = header.Version,
            ChangeSequence = header.ChangeSequence,
            Digest = TaskEvidence.Digest(new { operation, root, kind, run, revision, header.Version, header.ChangeSequence, change })
        });
    }
}
