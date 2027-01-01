using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;

namespace AgentFletch.FileSystemConsumer;

// Run the same seven tool calls in integration tests and in a package-only console.
internal sealed class EditingTask : IChatClient
{
    public static async Task<Guid> VerifyAsync(DirectoryInfo project, IAgentStore store, CancellationToken token)
    {
        var docs = project.CreateSubdirectory("docs");
        string guide = Path.Join(docs.FullName, "guide.md");
        string sibling = Path.Join(docs.FullName, "other.md");
        string decoy = Path.Join(project.FullName, "decoy.txt");
        File.WriteAllBytes(guide, "\uFEFFBuild\r\nbuild-old\n"u8.ToArray());
        File.WriteAllText(sibling, "unchanged");
        File.WriteAllText(decoy, "build-old");
        using var model = new EditingTask();
        var tools = FileSystemTools.Create(new(project.FullName), [new("project", project.FullName, true)]);
        var agent = new AgentDefinition("editor", "", model, tools);
        var runner = new AgentRunner(store);
        var thread = await runner.CreateThreadAsync(agent.Id, token);
        var result = await runner.RunAsync(agent, thread.Id,
            "Correct the build command in the markdown guide, add a change note and verify both.", token);
        Check(result.Run.Status == RunStatus.Completed && result.Run.ToolCalls == 7);
        VerifyReceipts(await store.ReadAsync(thread.Id, token));
        VerifyTree(project);
        return thread.Id;
    }

    internal static void VerifyReceipts(ThreadSnapshot snapshot)
    {
        Check(snapshot.Thread.ActiveRunId == null);
        var run = snapshot.Runs[0];
        var calls = snapshot.Invocations.Where(c => c.RunId == run.Id).ToArray();
        string[] names = ["glob", "grep", "read_file", "edit_file", "write_file", "read_file", "read_file"];
        Check(run.Status == RunStatus.Completed && calls.Length == names.Length);
        for (int i = 0; i < calls.Length; i++)
        {
            var c = calls[i];
            Check(c.Status == InvocationStatus.Succeeded && c.StartedUtc.HasValue && c.Call.CallId == $"call{i}" && c.Call.Name == names[i] &&
                c.Result is { IsError: false } r && r.Name == c.Call.Name && r.CallId == c.Call.CallId);
        }

        void VerifyFile(int index, ReadOnlySpan<byte> bytes)
        {
            var result = JsonElement.Parse(calls[index].Result!.Text);
            Check(result.GetProperty("bytes").GetInt32() == bytes.Length &&
                result.GetProperty("revision").ValueEquals(Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        VerifyFile(2, "\uFEFFBuild\r\nbuild-old\n"u8);
        foreach (int i in new[] { 3, 5 }) VerifyFile(i, "\uFEFFBuild\r\nbuild-new\n"u8);
        foreach (int i in new[] { 4, 6 }) VerifyFile(i, "Updated build command.\n"u8);
    }

    internal static void VerifyTree(DirectoryInfo project)
    {
        Check(Directory.GetFileSystemEntries(project.FullName, "*", SearchOption.AllDirectories).Length == 5);
        Check(File.ReadAllBytes(Path.Join(project.FullName, "docs", "guide.md")).AsSpan().SequenceEqual("\uFEFFBuild\r\nbuild-new\n"u8));
        Check(File.ReadAllBytes(Path.Join(project.FullName, "changes.txt")).AsSpan().SequenceEqual("Updated build command.\n"u8));
        Check(File.ReadAllBytes(Path.Join(project.FullName, "docs", "other.md")).AsSpan().SequenceEqual("unchanged"u8));
        Check(File.ReadAllBytes(Path.Join(project.FullName, "decoy.txt")).AsSpan().SequenceEqual("build-old"u8));
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Filesystem task verification failed.");
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
        JsonElement Result(int index)
        {
            Check(results[index].CallId == $"call{index}");
            var value = JsonElement.Parse((string)results[index].Result!);
            Check(value.GetProperty("error").ValueKind == JsonValueKind.Null);
            return value;
        }
        if (results.Length != 0) Result(results.Length - 1);
        if (results.Length == 1)
            Check(Result(0).GetProperty("items").GetArrayLength() == 2);
        if (results.Length == 2)
            Check(Result(1).GetProperty("items").GetArrayLength() == 1);
        string root = "project";
        if (results.Length == 7)
        {
            Check(Result(5).GetProperty("lines")[1].GetProperty("text").GetString() == "build-new\n");
            Check(Result(6).GetProperty("lines")[0].GetProperty("text").GetString() == "Updated build command.\n");
            yield return new(ChatRole.Assistant, "verified") { FinishReason = ChatFinishReason.Stop };
            yield break;
        }

        string Guide() => Result(1).GetProperty("items")[0].GetProperty("path").GetString()!;
        (string name, object args) call = results.Length switch
        {
            0 => ("glob", new { root, pattern = "**/*.md" }),
            1 => ("grep", new { root, text = "build-old", pattern = "**/*.md" }),
            2 or 5 => ("read_file", new { root, path = Guide() }),
            3 => ("edit_file", new
            {
                root,
                path = Guide(),
                oldText = "build-old",
                newText = "build-new",
                expectedRevision = Result(2).GetProperty("revision").GetString()
            }),
            4 => ("write_file", new { root, path = "changes.txt", mode = "create", content = "Updated build command.\n" }),
            _ => ("read_file", new { root, path = "changes.txt" })
        };
        var input = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(call.args))!;
        yield return new(ChatRole.Assistant, [new FunctionCallContent($"call{results.Length}", call.name, input)])
        { FinishReason = ChatFinishReason.ToolCalls };
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
