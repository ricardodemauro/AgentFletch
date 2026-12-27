using System.Security.Cryptography;

namespace AgentFletch.Tools.FileSystem;

internal sealed record Document(string Text, bool Bom, int Bytes, string Revision)
{
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static Document Load(Linux.Entry entry, FileLimits limits, CancellationToken token)
    {
        if (entry.IsDirectory)
            throw new Rejected("denied");
        if (entry.Size < 0 || entry.Size > limits.FileBytes)
            throw new Rejected("limit_exceeded");
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(entry.Path);
        if (stream.Length != entry.Size)
            throw new Rejected("conflict");
        var bytes = new byte[(int)entry.Size];
        for (int pos = 0; pos < bytes.Length; pos += 16384)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(pos, Math.Min(16384, bytes.Length - pos)));
        }
        if (stream.Length != entry.Size)
            throw new Rejected("conflict");
        bool bom = bytes.AsSpan().StartsWith("\uFEFF"u8);
        int offset = bom ? 3 : 0;
        var text = Scope.Utf8.GetString(bytes, offset, bytes.Length - offset);
        if (text.Contains('\0'))
            throw new Rejected("unsupported");
        return new(text, bom, bytes.Length, Hash(bytes));
    }

    internal IEnumerable<(int Number, int Start, int Length)> Lines(CancellationToken token)
    {
        int start = 0, number = 0;
        while (start < Text.Length)
        {
            token.ThrowIfCancellationRequested();
            int next = Text.AsSpan(start).IndexOfAny('\r', '\n');
            int end = next < 0 ? Text.Length : start + next + 1;
            if (end < Text.Length && Text[end - 1] == '\r' && Text[end] == '\n')
                end++;
            yield return (++number, start, end - start);
            start = end;
        }
    }
}

internal sealed class Read(Scope scope) : Tool<ReadInput, Page>(scope, "read_file",
    "Read UTF-8 lines and revision. Offset starts at 1. Limit 1-200.", error => new(error))
{
    protected override Page Run(ReadInput input, CancellationToken token)
    {
        if (input.Offset < 1 || input.Limit is < 1 or > 200)
            throw new Rejected("invalid_argument");
        var doc = Document.Load(Bound.Resolve(Bound.Grant(input.Root), input.Path), Bound.Limits, token);
        List<Line> lines = [];
        int total = 0, remaining = Bound.Limits.ResultBytes;
        int? next = null;
        foreach (var (number, start, length) in doc.Lines(token))
        {
            total = number;
            if (number < input.Offset || next != null)
                continue;
            if (lines.Count == input.Limit || length > remaining)
            {
                next = number;
                continue;
            }
            var line = new Line(number, doc.Text.Substring(start, length));
            remaining -= Scope.Size(line) + (lines.Count == 0 ? 0 : 1);
            if (remaining < 0)
                next = number;
            else
                lines.Add(line);
        }
        while (true)
        {
            if (lines.Count == 0 && next.HasValue)
                throw new Rejected("limit_exceeded");
            var result = new Page(null, [.. lines], total, lines.Count, doc.Bytes, doc.Revision, next);
            if (Scope.Size(result) <= Bound.Limits.ResultBytes)
                return result;
            next = lines[^1].Number;
            lines.RemoveAt(lines.Count - 1);
        }
    }
}
