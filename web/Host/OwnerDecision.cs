using System.Text;

internal sealed record OwnerDecision(string Mode, Guid Run, string Digest)
{
    private static string Marker(string directory, Guid thread) => Path.Join(directory, $"{thread:N}.decision");
    private string Stamp(string action) => $"{Mode} {Run:N} {Digest} {action}";

    // The marker is an irreversible decision, never a job to dispatch on restart.
    internal string Decision(string directory, Guid thread)
    {
        var path = Marker(directory, thread);
        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget != null) return "unconfirmed";
            if (!file.Exists) return "pending";
            if (file.Length > 160) return "unconfirmed";
            var saved = File.ReadAllText(path);
            return saved == Stamp("approved") ? "approved" : saved == Stamp("rejected") ? "rejected" : "unconfirmed";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "unconfirmed"; }
    }

    internal bool Decide(string directory, Guid thread, bool approve)
    {
        try
        {
            using var file = new FileStream(Marker(directory, thread), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(Encoding.ASCII.GetBytes(Stamp(approve ? "approved" : "rejected")));
            file.Flush(true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
