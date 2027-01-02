namespace AgentFletch.Storage.Sqlite;

internal static class RunLeaseFile
{
    internal static FileStream Acquire(string directory, Guid runId)
    {
        var path = Path.Combine(directory, $"agentfletch-{runId:N}.lease");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new InvalidOperationException("Cannot establish exclusive ownership.", error); }
    }
}
