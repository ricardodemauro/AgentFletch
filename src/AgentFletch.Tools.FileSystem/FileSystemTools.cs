using System.Text;
using System.Text.Json;

namespace AgentFletch.Tools.FileSystem;

public sealed record FileGrant(string Name, string Directory, bool Writable = false);

public sealed record FileLimits(int FileBytes = 1 << 20, int ResultBytes = 32768,
    int Depth = 12, int Entries = 2000, int ScanBytes = 8 << 20, int Results = 100);

/// <summary>Construct once per agent, for trusted isolated local trees only. The host
/// must exclude concurrent mutations through publication and provide OS isolation.</summary>
public static class FileSystemTools
{
    public static IReadOnlyList<ITool> Create(AgentWorkspace workspace, IEnumerable<FileGrant> grants,
        FileLimits? limits = null) => Bind(workspace, grants, limits ?? new());

    internal static IReadOnlyList<ITool> Bind(AgentWorkspace workspace, IEnumerable<FileGrant> grants,
        FileLimits limits, Action<bool>? publicationProbe = null)
    {
        var scope = new Scope(workspace, grants, limits);
        if (scope.Roots.Count == 0)
            return [];
        List<ITool> tools = [new Read(scope), new Glob(scope), new Grep(scope)];
        if (scope.Roots.Values.Any(g => g.Writable))
        {
            var writer = new Writer(scope, publicationProbe);
            tools.Add(new Write(scope, writer));
            tools.Add(new Edit(scope, writer));
        }
        return tools;
    }
}

internal sealed record ReadInput(string Root, string Path, int Offset = 1, int Limit = 100);
internal sealed record GlobInput(string Root, string Pattern);
internal sealed record GrepInput(string Root, string Text, string? Pattern = null);
internal sealed record WriteInput(string Root, string Path, string Mode, string Content, string? ExpectedRevision = null);
internal sealed record EditInput(string Root, string Path, string OldText, string NewText, string ExpectedRevision,
    int? Occurrence = null);

internal sealed record Line(int Number, string Text);
internal sealed record Hit(string Path, string Kind, int? Line = null, string? Snippet = null);
internal sealed record Page(string? Error, Line[]? Lines = null, int TotalLines = 0, int Returned = 0,
    int Bytes = 0, string? Revision = null, int? NextOffset = null);
internal sealed record Matches(string? Error, Hit[]? Items = null, int Visited = 0, int Skipped = 0,
    int Bytes = 0, bool Truncated = false);
internal sealed record Receipt(string? Error, string? Path = null, int Bytes = 0, string? Revision = null);

internal sealed class Rejected(string code) : Exception(code);

internal abstract class Tool<T, R>(Scope scope, string name, string description, Func<string, R> failure)
    : ITool<T, R>
{
    protected Scope Bound { get; } = scope;
    public string Name => name;
    public string Description { get; } = description + " Relative paths. Roots: " +
        string.Join(", ", scope.Roots.Values.Select(g => g.Name + (g.Writable ? " (read/write)" : " (read)")));

    protected abstract R Run(T input, CancellationToken token);

    public ValueTask<R> ExecuteAsync(T input, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return new(Run(input, cancellationToken));
        }
        catch (Rejected e) { return new(failure(e.Message)); }
        catch (UnauthorizedAccessException) { return new(failure("denied")); }
        catch (IOException) { return new(failure("io_error")); }
        catch (DecoderFallbackException) { return new(failure("unsupported")); }
        catch (EncoderFallbackException) { return new(failure("invalid_argument")); }
        catch (Exception e) when (e is PlatformNotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return new(failure("unsupported"));
        }
    }
}

internal sealed class Scope
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json).Length;

    internal FileLimits Limits { get; }
    private readonly Dictionary<string, FileGrant> _roots = [];
    internal IReadOnlyDictionary<string, FileGrant> Roots => _roots;

    internal Scope(AgentWorkspace workspace, IEnumerable<FileGrant> grants, FileLimits limits)
    {
        if (limits is not
            {
                FileBytes: > 0 and <= 1 << 20, ResultBytes: >= 256 and <= 32768,
                Depth: > 0 and <= 12, Entries: > 0 and <= 2000, ScanBytes: > 0 and <= 8 << 20, Results: > 0 and <= 100
            })
            throw new ArgumentOutOfRangeException(nameof(limits));
        Limits = limits;
        foreach (var grant in grants)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Requires Linux statx and renameat2.");
            var dir = grant.Directory;
            if (grant.Name is not { Length: > 0 and <= 32 } ||
                grant.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-') ||
                Roots.Count >= 32 || string.IsNullOrEmpty(dir) || !dir.StartsWith('/') || dir == "/" ||
                dir.Split('/')[1] is "proc" or "sys" or "dev" ||
                (dir != workspace.Root && !workspace.SharedRoots.Contains(dir)) ||
                Roots.Values.Any(g => (g.Directory + "/").StartsWith(dir + "/", StringComparison.Ordinal)
                    || (dir + "/").StartsWith(g.Directory + "/", StringComparison.Ordinal)) ||
                !_roots.TryAdd(grant.Name, grant))
                throw new ArgumentException("Invalid or overlapping grant.");
            try
            {
                Utf8.GetByteCount(dir);
                ValidateRoot(dir);
            }
            catch (EncoderFallbackException) { throw new ArgumentException("Invalid grant path."); }
            catch (Rejected) { throw new ArgumentException("Unsafe or unavailable directory."); }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
            {
                throw new PlatformNotSupportedException("Requires Linux statx.");
            }
        }
    }

    internal FileGrant Grant(string name, bool write = false)
    {
        if (!Roots.TryGetValue(name, out var grant) || write && !grant.Writable)
            throw new Rejected("denied");
        return grant;
    }

    internal static ulong ValidateRoot(string root)
    {
        string path = "/";
        ulong mount = 0;
        foreach (var segment in root[1..].Split('/'))
        {
            CheckName(segment);
            path = Path.Join(path, segment);
            var info = Linux.Inspect(path);
            if (!info.IsDirectory)
                throw new Rejected("denied");
            mount = info.Mount;
        }
        return mount;
    }

    private static readonly string[] Sensitive =
        ["credential", "secret", "password", "passwd", "token", "settings.", "auth.json", "api_key", "api-key", "apikey",
         "private_key", "private-key", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "authorized_keys",
         "known_hosts", "netrc", "npmrc", "nuget.config", "kubeconfig", "config.", ".config", ".env.", "keystore", "keyring"];
    private static readonly string[] Extensions =
        [".pem", ".key", ".crt", ".cer", ".pfx", ".p12", ".der", ".jks", ".env", ".kdbx", ".ppk"];

    internal static void CheckName(string part, bool pattern = false)
    {
        if (part.Length == 0 || part[0] is '.' or ' ' || part[^1] is '.' or ' ' ||
            part.Any(c => char.IsControl(c) || "<>:\"\\|~\uFFFD".Contains(c) || !pattern && c is '*' or '?') ||
            Sensitive.Any(s => part.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
            Extensions.Any(s => part.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            throw new Rejected("denied");
        var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CONFIG" or "GIT" or "SSH"
            || stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]))
            throw new Rejected("denied");
    }

    internal static string[] Parts(string path, bool pattern = false)
    {
        if (Utf8.GetByteCount(path) > 512)
            throw new Rejected("limit_exceeded");
        var parts = path.Split('/');
        foreach (var part in parts)
            CheckName(part, pattern);
        return parts;
    }

    internal Linux.Entry Resolve(FileGrant root, string relative, bool allowMissing = false)
    {
        var parts = Parts(relative);
        var mount = ValidateRoot(root.Directory);
        string path = root.Directory;
        Linux.Entry info = default;
        for (int i = 0; i < parts.Length; i++)
        {
            path = Path.Join(path, parts[i]);
            bool last = i == parts.Length - 1;
            info = Linux.Inspect(path, last && allowMissing);
            if (info.Exists && info.Mount != mount || !last && !info.IsDirectory)
                throw new Rejected("denied");
        }
        return info;
    }

    internal static void Revalidate(FileGrant root) => ValidateRoot(root.Directory);
}
