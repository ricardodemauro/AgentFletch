using System.Text.RegularExpressions;

// Private metadata, outside the granted folder. The host holds owner.lock for
// the entire lifetime of this immutable set. Never accept a revision from HTTP.
internal sealed class EditorGrant
{
    private static readonly Regex Name = new(@"\A[a-z][a-z0-9-]{0,31}\.txt\z");
    private static readonly Regex Reserved = new(
        @"\A(?:aux|con|prn|nul|com[0-9]|lpt[0-9]|git|ssh)\.|kubeconfig|config\.|credential|secret|password|passwd|token|settings\.|api-?key|private-?key|netrc|npmrc|keystore|keyring");

    internal static bool Canonical(string name) => Name.IsMatch(name) && !Reserved.IsMatch(name);

    private readonly string directory, revision;
    internal string[] Files { get; }
    internal bool Allows(string path) => Files.Contains(path, StringComparer.Ordinal);

    internal EditorGrant(string directory, string alias, string? selection)
    {
        this.directory = directory;
        if (selection?.Length > 295) throw new InvalidDataException("Invalid editor allowlist.");
        Files = (selection ?? "notes.txt,report.txt").Split(',');
        if (Files.Length is < 1 or > 8 || Files.Any(name => !Canonical(name)) ||
            Files.Distinct(StringComparer.Ordinal).Count() != Files.Length)
            throw new InvalidDataException("Invalid editor allowlist.");
        Array.Sort(Files, StringComparer.Ordinal);
        var policy = NoteRequest.Hash($"v1:{alias}:{string.Join(',', Files)}");
        var current = Current(directory);
        var saved = Existing(current);
        if (saved != null && saved.StartsWith(policy + ":", StringComparison.Ordinal))
        {
            revision = saved;
            return;
        }
        revision = $"{policy}:{Guid.NewGuid():N}";
        var stage = current + "." + Guid.NewGuid().ToString("N");
        Save(stage, revision);
        File.Move(stage, current, saved != null);
    }

    private static string Current(string directory) => Path.Join(directory, "editor.revision");
    internal static void Disable(string directory)
    {
        var path = Current(directory);
        if (Existing(path) != null) File.Delete(path);
    }

    // Never replace or remove an unrecognized operator file.
    private static string? Existing(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget == null && !file.Exists) return null;
        var saved = Read(path);
        if (saved == null || !Regex.IsMatch(saved, @"\A[a-f0-9]{64}:[a-f0-9]{32}\z"))
            throw new InvalidDataException("Invalid editor revision.");
        return saved;
    }

    private static string? Read(string path)
    {
        var file = new FileInfo(path);
        return file is { LinkTarget: null, Exists: true, Length: <= 97 } ? System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path)) : null;
    }

    private static void Save(string path, string value)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(System.Text.Encoding.ASCII.GetBytes(value));
        file.Flush(true);
    }

    private string Marker(Guid thread) => Path.Join(directory, $"{thread:N}.editor");
    private string Stamp(Guid thread) => NoteRequest.Hash($"{thread:N}:{revision}");
    internal void Bind(Guid thread) => Save(Marker(thread), Stamp(thread));
    internal bool Active(Guid thread)
    {
        try { return Read(Current(directory)) == revision && Read(Marker(thread)) == Stamp(thread); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
