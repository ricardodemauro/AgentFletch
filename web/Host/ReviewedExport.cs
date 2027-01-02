using AgentFletch.Tools.FileSystem;

// Only the operator chooses which immutable entries exist. Neither an HTTP
// field nor a model argument is ever joined to a filesystem path.
internal sealed class ReviewedExport
{
    internal sealed record Entry(string Root, string? Digest);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Func<bool> current;
    private int retired;
    internal string Id { get; }
    internal Guid Generation { get; } = Guid.NewGuid();
    internal string[] Aliases => entries.Keys.ToArray();

    private ReviewedExport(string id, Func<bool> current)
    {
        Id = id;
        this.current = current;
    }

    internal bool Current()
    {
        if (Volatile.Read(ref retired) != 0) return false;
        try { if (current()) return true; }
        catch (Exception e) when (e is IOException or Rejected or UnauthorizedAccessException) { }
        Interlocked.Exchange(ref retired, 1);
        return false;
    }

    internal Entry? Resolve(string? alias) =>
        alias != null && Current() ? entries.GetValueOrDefault(alias) : null;

    internal static ReviewedExport Legacy(string directory, string revision)
    {
        if (!Guid.TryParseExact(revision, "N", out var id) || id == Guid.Empty || id.ToString("N") != revision)
            throw new InvalidDataException();
        var root = Path.Join(directory, "owner-exports", revision, "manual");
        Linux.PrivateRoot(root);
        var result = new ReviewedExport(revision, () => true);
        result.entries.Add("manual", new(root, null));
        return result;
    }

    internal static ReviewedExport? Discover(string directory)
    {
        if (Path.GetFileName(directory) != ".agentfletch-demo") return null;
        try { return Load(directory); }
        catch (Exception e) when (e is Rejected or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine("Invalid private workspace export. Reviewed reads are disabled.");
            return null;
        }
    }

    private static ReviewedExport? Load(string directory)
    {
        var root = Path.Join(Path.GetDirectoryName(directory), "AgentFletch-Exports");
        if ((root + "/").StartsWith(AppContext.BaseDirectory, StringComparison.Ordinal) ||
            AppContext.BaseDirectory.StartsWith(root + "/", StringComparison.Ordinal)) return null;
        if (!Linux.Inspect(root, allowMissing: true).Exists) return null;
        var mount = Linux.PrivateRoot(root);
        Linux.RequirePrivateDirectory(directory, mount);
        var path = Path.Join(root, "index-v1");
        string Index()
        {
            if (Linux.PrivateRoot(root) != mount) throw new Rejected("denied");
            Linux.RequirePrivateDirectory(directory, mount);
            if (Linux.Inspect(path) is not { IsDirectory: false, Replaceable: true }) throw new Rejected("denied");
            using var file = Linux.OpenPrivate(path);
            var bytes = new byte[Linux.PrivateSize(file, path, mount)];
            if (RandomAccess.Read(file, bytes, 0) != bytes.Length ||
                Linux.PrivateSize(file, path, mount) != bytes.Length) throw new Rejected("denied");
            return System.Text.Encoding.ASCII.GetString(bytes);
        }
        var index = Index();
        if (index.Split('\n') is not [var revision, var guide, var notice, ""] ||
            !Guid.TryParseExact(revision, "N", out var id) || id == Guid.Empty || id.ToString("N") != revision)
            throw new InvalidDataException("Invalid workspace index.");
        var result = new ReviewedExport(revision, () => Index() == index);
        Add("guide", guide);
        Add("notice", notice);
        return result;

        void Add(string alias, string line)
        {
            if (line.Split(':') is not [var key, var hash] || key != alias || hash.Length != 64 ||
                !hash.All(char.IsAsciiHexDigitLower)) throw new InvalidDataException("Invalid workspace entry.");
            var folder = Path.Join(root, alias);
            if (Linux.PrivateRoot(folder) != mount) throw new Rejected("denied");
            result.entries.Add(alias, new(folder, hash));
        }
    }
}
