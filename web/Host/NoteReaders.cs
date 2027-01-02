using System.Text.Json;
using AgentFletch;

// Filter before AgentRunner journals the result. Both adapters invoke the existing
// native descriptor once, with the original tool context and cancellation token.
internal sealed class NoteReader(ToolDescriptor native, EditorGrant grant, Func<string, bool> containsKey) : ITool<NoteReader.Input, NoteReader.Page>
{
    public sealed record Input(string Root, string Path, int Limit);
    public sealed record Page(string? Text, string? Revision, string? Error);
    public string Name => "read_file";
    public string Description => "Read one complete public note.";

    public async ValueTask<Page> ExecuteAsync(Input input, ToolContext context, CancellationToken token)
    {
        if (input is not { Root: "notes", Limit: 200 } || !grant.Allows(input.Path)) return new(null, null, "denied");
        var args = JsonSerializer.Serialize(new { root = input.Root, path = input.Path, limit = input.Limit });
        var page = await native.InvokeAsync(args, context, token);
        if (page.GetProperty("error").ValueKind != JsonValueKind.Null || page.GetProperty("nextOffset").ValueKind != JsonValueKind.Null)
            return new(null, null, "unavailable");
        var text = string.Concat(page.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString()));
        var hash = NoteRequest.Hash(text);
        return NoteRequest.Safe(text) && !containsKey(text) && page.GetProperty("revision").ValueEquals(hash)
            ? new(text, hash, null) : new(null, null, "unsupported");
    }
}

internal sealed class NoteList(ToolDescriptor native, EditorGrant grant) : ITool<NoteList.Input, NoteList.Listing>
{
    public sealed record Input(string Root, string Pattern);
    public sealed record Listing(string[]? Files);
    public string Name => "glob";
    public string Description => "List visible note names only.";

    public async ValueTask<Listing> ExecuteAsync(Input input, ToolContext context, CancellationToken token)
    {
        if (input is not { Root: "notes", Pattern: "*.txt" }) return new(null);
        var matches = await native.InvokeAsync("""{"root":"notes","pattern":"*.txt"}""", context, token);
        if (matches.GetProperty("error").ValueKind != JsonValueKind.Null || matches.GetProperty("truncated").GetBoolean())
            return new(null);
        return new([.. matches.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").ValueEquals("file"))
            .Select(i => i.GetProperty("path").GetString()!).Where(grant.Allows)]);
    }
}
