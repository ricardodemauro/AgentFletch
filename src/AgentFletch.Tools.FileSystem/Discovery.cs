using System.Text;

namespace AgentFletch.Tools.FileSystem;

internal sealed class Glob(Scope scope) : Tool<GlobInput, Matches>(scope, "glob",
    "Find files and directories by ordinal pattern. Use *, ? and whole-segment **.", e => new(e))
{
    protected override Matches Run(GlobInput input, CancellationToken token) =>
        new Discovery(Bound, Bound.Grant(input.Root), input.Pattern, null, token).Search();
}

internal sealed class Grep(Scope scope) : Tool<GrepInput, Matches>(scope, "grep",
    "Find a literal on a single line. Optional glob filter. Case sensitive.", e => new(e))
{
    protected override Matches Run(GrepInput input, CancellationToken token)
    {
        if (input.Text.Length == 0 || input.Text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new Rejected("invalid_argument");
        if (Scope.Utf8.GetByteCount(input.Text) > 1024)
            throw new Rejected("limit_exceeded");
        return new Discovery(Bound, Bound.Grant(input.Root), input.Pattern ?? "**", input.Text, token).Search();
    }
}

internal sealed class Discovery(Scope scope, FileGrant root, string pattern, string? text, CancellationToken token)
{
    private readonly string[] _parts = Scope.Parts(pattern, true);
    private readonly List<Hit> _hits = [];
    private int _visited, _skipped, _bytes;
    private bool _stop, _truncated;

    internal Matches Search()
    {
        if (_parts.Any(p => p != "**" && p.Contains("**", StringComparison.Ordinal)))
            throw new Rejected("invalid_argument");
        Scope.Revalidate(root);
        Walk("", 1);
        return Result();
    }

    private Matches Result() => new(null, [.. _hits.OrderBy(h => h.Path, StringComparer.Ordinal)],
        _visited, _skipped, _bytes, _truncated);

    private void Walk(string prefix, int depth)
    {
        using var files = Directory.EnumerateFileSystemEntries(Path.Join(root.Directory, prefix),
            "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).GetEnumerator();
        while (!_stop)
        {
            token.ThrowIfCancellationRequested();
            if (_visited >= scope.Limits.Entries)
            {
                _stop = _truncated = true;
                return;
            }
            if (!files.MoveNext())
                return;
            _visited++;
            string relative = prefix + Path.GetFileName(files.Current);
            try
            {
                var entry = scope.Resolve(root, relative);
                if ((text == null || !entry.IsDirectory) && MatchesPath(relative))
                {
                    if (text == null)
                        Add(new(relative, entry.IsDirectory ? "directory" : "file"));
                    else
                        Scan(entry, relative, text);
                }
                if (!_stop && entry.IsDirectory)
                {
                    if (depth >= scope.Limits.Depth)
                        _truncated = true;
                    else
                        Walk(relative + "/", depth + 1);
                }
            }
            catch (Exception e) when (e is Rejected or IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                _skipped++;
            }
        }
    }

    private void Scan(Linux.Entry entry, string relative, string literal)
    {
        if (entry.Size > scope.Limits.FileBytes)
            throw new Rejected("limit_exceeded");
        if (entry.Size > scope.Limits.ScanBytes - _bytes)
        {
            _stop = _truncated = true;
            return;
        }
        _bytes += (int)entry.Size;
        var doc = Document.Load(entry, scope.Limits, token);
        foreach (var (number, start, length) in doc.Lines(token))
        {
            int index = doc.Text.IndexOf(literal, start, length, StringComparison.Ordinal);
            if (index < 0)
                continue;
            int left = Math.Max(start, index - 64);
            int right = Math.Min(start + length, index + literal.Length + 64);
            if (char.IsLowSurrogate(doc.Text[left]))
                left--;
            if (char.IsHighSurrogate(doc.Text[right - 1]))
                right++;
            Add(new(relative, "file", number, doc.Text[left..right].TrimEnd('\r', '\n')));
            if (_stop)
                break;
        }
    }

    private void Add(Hit hit)
    {
        _hits.Add(hit);
        // Reserve the widest possible final counters, including JSON escaping.
        if (Scope.Size(Result() with { Visited = 2000, Skipped = 2000, Bytes = 8388608, Truncated = false })
            > scope.Limits.ResultBytes)
        {
            _hits.RemoveAt(_hits.Count - 1);
            _stop = _truncated = true;
        }
        else if (_hits.Count >= scope.Limits.Results)
            _stop = _truncated = true;
    }

    // Dynamic programming across segments, then across characters within one
    // segment. No regex compilation, recursion or exponential wildcard expansion.
    private bool MatchesPath(string path)
    {
        string[] segments = path.Split('/');
        Span<bool> row = stackalloc bool[segments.Length + 1];
        row.Clear();
        row[0] = true;
        foreach (var part in _parts)
        {
            if (part == "**")
            {
                for (int i = 1; i < row.Length; i++)
                    row[i] |= row[i - 1];
            }
            else
            {
                for (int i = segments.Length; i > 0; i--)
                    row[i] = row[i - 1] && Segment(part, segments[i - 1]);
                row[0] = false;
            }
        }
        return row[^1];
    }

    private static bool Segment(string part, string segment)
    {
        Span<bool> row = stackalloc bool[segment.Length + 1];
        row.Clear();
        row[0] = true;
        foreach (char c in part)
        {
            if (c == '*')
            {
                for (int i = 1; i < row.Length; i++)
                    row[i] |= row[i - 1];
            }
            else
            {
                for (int i = segment.Length; i > 0; i--)
                    row[i] = row[i - 1] && (c == '?' || c == segment[i - 1]);
                row[0] = false;
            }
        }
        return row[^1];
    }
}
