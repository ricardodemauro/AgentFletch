namespace AgentFletch.Tools.FileSystem;

internal sealed class Write(Scope scope, Writer writer) : Tool<WriteInput, Receipt>(scope, "write_file",
    "Use mode create for a new file or overwrite with expectedRevision from read_file.", e => new(e))
{
    protected override Receipt Run(WriteInput input, CancellationToken token)
    {
        if (input.Mode is not ("create" or "overwrite") || (input.Mode == "create") != (input.ExpectedRevision == null))
            throw new Rejected("invalid_argument");
        return writer.Apply(input.Root, input.Path, input.ExpectedRevision, _ => input.Content, token);
    }
}

internal sealed class Edit(Scope scope, Writer writer) : Tool<EditInput, Receipt>(scope, "edit_file",
    "Replace unique oldText once or select a 1-based non-overlapping occurrence. Use revision from read_file.",
    e => new(e))
{
    protected override Receipt Run(EditInput input, CancellationToken token)
    {
        if (input.OldText.Length == 0 || input.Occurrence <= 0 || input.OldText.Contains('\0'))
            throw new Rejected("invalid_argument");
        return writer.Apply(input.Root, input.Path, input.ExpectedRevision, Replace, token);

        string Replace(string text)
        {
            int start = 0;
            for (int i = 1; ; i++)
            {
                token.ThrowIfCancellationRequested();
                int match = text.IndexOf(input.OldText, start, StringComparison.Ordinal);
                if (match < 0)
                    throw new Rejected("not_found");
                if (input.Occurrence == null &&
                    text.IndexOf(input.OldText, match + 1, StringComparison.Ordinal) >= 0)
                    throw new Rejected("ambiguous");
                int end = match + input.OldText.Length;
                if (i == (input.Occurrence ?? 1))
                    return string.Concat(text.AsSpan(0, match), input.NewText, text.AsSpan(end));
                start = end;
            }
        }
    }
}

internal sealed class Writer(Scope scope, Action<bool>? publicationProbe)
{
    internal Receipt Apply(string name, string path, string? revision, Func<string, string> transform,
        CancellationToken token)
    {
        var grant = scope.Grant(name, true);
        if (revision != null && (revision.Length != 64 || !revision.All(char.IsAsciiHexDigitLower)))
            throw new Rejected("invalid_argument");

        var entry = scope.Resolve(grant, path, true);
        Document? before = Verify(entry);
        string content = transform(before?.Text ?? "");
        if (content.StartsWith('\uFEFF') || content.Contains('\0'))
            throw new Rejected("invalid_argument");
        if (before?.Bom == true)
            content = "\uFEFF" + content;
        if (Scope.Utf8.GetByteCount(content) > scope.Limits.FileBytes)
            throw new Rejected("limit_exceeded");
        byte[] data = Scope.Utf8.GetBytes(content);
        var result = new Receipt(null, path, data.Length, Document.Hash(data));
        if (Scope.Size(result) > scope.Limits.ResultBytes)
            throw new Rejected("limit_exceeded");

        token.ThrowIfCancellationRequested();
        var stage = Path.Join(Path.GetDirectoryName(entry.Path), ".af-" + Guid.NewGuid().ToString("N"));
        bool owned = false;
        try
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException();
            using (var file = new FileStream(stage, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                owned = true;
                token.ThrowIfCancellationRequested();
                file.Write(data);
                file.Flush(true);
            }
            publicationProbe?.Invoke(false);
            Verify(scope.Resolve(grant, path, true));
            token.ThrowIfCancellationRequested();
            try { Linux.Publish(stage, entry.Path, revision == null); }
            catch (InvalidOperationException)
            {
                // A cleanup error must never replace an indeterminate result with
                // an ordinary io_error. Leave any residue for host reconciliation.
                owned = false;
                throw;
            }
            owned = false;
            try { publicationProbe?.Invoke(true); }
            catch (Exception) { throw new InvalidOperationException("Publication uncertain."); }
            return result;
        }
        finally
        {
            if (owned)
                File.Delete(stage);
        }

        Document? Verify(Linux.Entry current)
        {
            if (current.Exists != (revision != null))
                throw new Rejected("conflict");
            if (!current.Exists)
                return null;
            if (!current.Replaceable)
                throw new Rejected("denied");
            var doc = Document.Load(current, scope.Limits, token);
            return doc.Revision == revision ? doc : throw new Rejected("conflict");
        }
    }
}
