using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;

namespace AgentFletch.UnitTests;

public sealed class FileSystemTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Root => _temp.CreateSubdirectory("data").FullName;
    private string Target => Path.Join(Root, "a");
    private static readonly ToolContext Context = new(Guid.NewGuid(), Guid.NewGuid(), "id");
    public void Dispose() => _temp.Delete(true);

    private AgentDefinition Agent(FileLimits? limits = null, Action<bool>? probe = null)
    {
        var shared = _temp.CreateSubdirectory("shared").FullName;
        FileGrant[] grants = [new("r", Root, true), new("s", shared)];
        var tools = FileSystemTools.Bind(new(Root, [shared]), grants, limits ?? new(), probe);
        grants[1] = new("s", shared, true);
        return new("id", "", new ScriptedChatClient(), tools);
    }

    private static Task<JsonElement> Call(AgentDefinition agent, string name, object args,
        CancellationToken? token = null) =>
        agent.ToolRegistry[name].InvokeAsync(JsonSerializer.Serialize(args), Context, token ?? Token).AsTask();
    private static string? Error(JsonElement result) => result.GetProperty("error").GetString();
    private static Task<JsonElement> Read(AgentDefinition agent, string path = "a") =>
        Call(agent, "read_file", new { root = "r", path });
    private static Task<JsonElement> Create(AgentDefinition agent, string path, string content = "x") =>
        Call(agent, "write_file", new { root = "r", path, mode = "create", content });
    private static Task<JsonElement> Edit(AgentDefinition agent, string revision, int? occurrence = null) =>
        Call(agent, "edit_file", new { root = "r", path = "a", expectedRevision = revision, oldText = "aa", newText = "X", occurrence });

    [Fact]
    public void StatxRequiresSizeEvenWhenInodeIsAvailable()
    {
        // A real kernel can supply extra fields. Simulate both minimal responses.
        var rejected = Assert.Throws<Rejected>(() => Linux.RequireFields(0x110F));
        Assert.Equal("unsupported", rejected.Message);
        Linux.RequireFields(0x120F);
    }

    [Fact]
    public async Task KernelSizeControlsReadLimitInBytes()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllBytes(Target, "éé"u8.ToArray());
        Assert.Equal(4L, Linux.Inspect(Target).Size);
        Assert.Equal("limit_exceeded", Error(await Read(Agent(new(FileBytes: 3)))));
        var page = await Read(Agent(new(FileBytes: 4)));
        Assert.Null(Error(page));
        Assert.Equal(4, page.GetProperty("bytes").GetInt32());
    }

    [Fact]
    public async Task GrantsAreExplicitAndImmutable()
    {
        Assert.Empty(FileSystemTools.Create(new(Root), []));
        if (!OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => Agent());
            return;
        }
        var child = Directory.CreateDirectory(Path.Join(Root, "sub")).FullName;
        Assert.Throws<ArgumentException>(() => FileSystemTools.Create(new(Root), [new("x", child)]));
        Assert.Throws<ArgumentException>(() => FileSystemTools.Create(new(Root, [child]), [new("r", Root, true), new("s", child)]));
        Assert.Throws<ArgumentException>(() => FileSystemTools.Create(new(Root), [new("x", Root), new("y", Root)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Agent(new(Entries: 2001)));
        Assert.Equal(3, FileSystemTools.Create(new(Root), [new("r", Root)]).Count);
        var agent = Agent();
        Assert.All(agent.Tools, tool => Assert.DoesNotContain(Root, tool.Description));
        foreach (var root in new[] { "s", "unknown" })
            Assert.Equal("denied", Error(await Call(agent, "write_file", new { root, path = "a", mode = "create", content = "x" })));
        Assert.Empty(_temp.GetDirectories("shared").Single().GetFiles());
    }

    [DllImport("libc")]
    private static extern int mkfifo(string path, uint mode);
    [DllImport("libc")]
    private static extern int link(string original, string alias);

    [Fact]
    public async Task DenyBeforeOpenIncludingSpecialAndDanglingEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        var agent = Agent();
        var outside = Path.Join(_temp.FullName, "sibling");
        File.WriteAllText(outside, "sentinel");
        File.WriteAllText(Path.Join(Root, ".env"), "sentinel");
        File.CreateSymbolicLink(Target, outside);
        Directory.CreateSymbolicLink(Path.Join(Root, "escape"), _temp.FullName);
        File.CreateSymbolicLink(Path.Join(Root, "broken"), outside + "-absent");
        Assert.Equal(0, mkfifo(Path.Join(Root, "pipe"), 384));
        Assert.Equal(0, link(outside, Path.Join(Root, "hard")));
        string[] paths = ["../sibling", "x/../../sibling", outside, "a", "escape/sibling", "broken", "pipe", "hard",
            "x//b", @"..\outside", @"\\server\x", "C:/x", "x:ads", "/dev/null", "COM1.txt", "x.", "x ",
            ".git/config", ".env", ".absent", "missing/key.pem", "id_rsa", "secrets.json", "appsettings.json"];
        foreach (var path in paths)
        {
            Assert.Equal("denied", Error(await Read(agent, path)));
            Assert.Equal("denied", Error(await Create(agent, path)));
        }
        foreach (var result in new[] { await Call(agent, "glob", new { root = "r", pattern = "**" }),
            await Call(agent, "grep", new { root = "r", text = "sentinel" }) })
            Assert.Equal(0, result.GetProperty("items").GetArrayLength());
        Assert.Equal("sentinel", File.ReadAllText(outside));
        Assert.False(File.Exists(outside + "-absent"));
        Assert.Throws<ArgumentException>(() => FileSystemTools.Create(new(Path.Join(Root, "escape")),
            [new("r", Path.Join(Root, "escape"))]));
    }

    [Fact]
    public async Task ReadPagingEncodingAndEscapedLimits()
    {
        if (!OperatingSystem.IsLinux()) return;
        var agent = Agent(new(ResultBytes: 300));
        foreach (var value in new[] { "", "\uFEFF" })
        {
            File.WriteAllText(Target, value);
            Assert.Equal(0, (await Read(agent)).GetProperty("totalLines").GetInt32());
        }
        File.WriteAllText(Target, "\uFEFFone\r\ntwo\rthree\n");
        var page = await Call(agent, "read_file", new { root = "r", path = "a", offset = 2, limit = 1 });
        Assert.Equal("two\r", page.GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Equal(3, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(3, page.GetProperty("totalLines").GetInt32());
        var eof = await Call(agent, "read_file", new { root = "r", path = "a", offset = 4 });
        Assert.Equal(0, eof.GetProperty("returned").GetInt32());
        File.WriteAllText(Target, string.Concat(Enumerable.Repeat("é💡<\n", 20)));
        var escaped = await Read(agent);
        Assert.InRange(escaped.GetProperty("returned").GetInt32(), 1, 19);
        Assert.True(Encoding.UTF8.GetByteCount(escaped.GetRawText()) <= 300);
        File.WriteAllText(Target, new string('<', 100));
        Assert.Equal("limit_exceeded", Error(await Read(agent)));
        foreach (byte[] bytes in new byte[][] { [0], [0xFF], [0xC0, 0xAF] })
        {
            File.WriteAllBytes(Target, bytes);
            Assert.Equal("unsupported", Error(await Read(agent)));
        }
        File.WriteAllText(Target, new string('x', 1 << 20));
        Assert.Null(Error(await Call(Agent(), "read_file", new { root = "r", path = "a", offset = 2 })));
        File.AppendAllText(Target, "x");
        Assert.Equal("limit_exceeded", Error(await Read(Agent())));
    }

    [Fact]
    public async Task DiscoveryBoundsAndLiteralSearch()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateDirectory(Path.Join(Root, "sub"));
        File.WriteAllText(Path.Join(dir.FullName, "b.md"), ".*\nother\n.*");
        File.WriteAllText(Path.Join(Root, "a.md"), "regex\n.*");
        var agent = Agent();
        var hits = await Call(agent, "grep", new { root = "r", pattern = "**/?.md", text = ".*" });
        Assert.Equal(["a.md", "sub/b.md", "sub/b.md"], hits.GetProperty("items").EnumerateArray()
            .Select(h => h.GetProperty("path").GetString()));
        foreach (var limit in new FileLimits[] { new(Depth: 1), new(Entries: 1), new(Results: 1), new(ScanBytes: 1) })
            Assert.True((await Call(Agent(limit), "grep", new { root = "r", text = ".*" })).GetProperty("truncated").GetBoolean());
        Assert.Equal("limit_exceeded", Error(await Call(agent, "grep", new { root = "r", text = new string('a', 1025) })));
        Assert.Equal("denied", Error(await Call(agent, "glob", new { root = "r", pattern = "../**" })));
        Assert.Equal("invalid_argument", Error(await Call(agent, "glob", new { root = "r", pattern = "***" })));
        var pattern = string.Concat(Enumerable.Repeat("*a", 256));
        Assert.Null(Error(await Call(agent, "glob", new { root = "r", pattern })));
        Assert.Equal("limit_exceeded", Error(await Call(agent, "glob", new { root = "r", pattern = pattern + "a" })));
    }

    [Fact]
    public async Task OverlapsBomAndRevision()
    {
        if (!OperatingSystem.IsLinux()) return;
        var agent = Agent();
        File.WriteAllText(Target, "\uFEFFaaa\r\nb\n");
        var revision = (await Read(agent)).GetProperty("revision").GetString()!;
        Assert.Equal("ambiguous", Error(await Edit(agent, revision)));
        Assert.Equal("not_found", Error(await Edit(agent, revision, 2)));
        Assert.Equal("invalid_argument", Error(await Edit(agent, revision, 0)));
        Assert.Null(Error(await Edit(agent, revision, 1)));
        Assert.Equal("\uFEFFXa\r\nb\n"u8.ToArray(), File.ReadAllBytes(Target));
        Assert.Equal("conflict", Error(await Edit(agent, revision)));
        var current = (await Read(agent)).GetProperty("revision").GetString();
        var result = await Call(agent, "write_file", new { root = "r", path = "a", mode = "overwrite", content = "aaaa", expectedRevision = current });
        Assert.Null(Error(result));
        Assert.Null(Error(await Edit(agent, result.GetProperty("revision").GetString()!, 2)));
        Assert.Equal("\uFEFFaaX"u8.ToArray(), File.ReadAllBytes(Target));
        Assert.Equal("invalid_argument", Error(await Create(agent, "b", "\uFEFFx")));
        Assert.Null(Error(await Create(agent, "b", "x\uFEFF")));
        Assert.Equal("conflict", Error(await Create(agent, "b")));
    }

    [Fact]
    public async Task RestrictiveFilesAndEscapedResults()
    {
        if (!OperatingSystem.IsLinux()) return;
        var agent = Agent();
        File.WriteAllText(Target, "aa");
        var revision = (await Read(agent)).GetProperty("revision").GetString()!;
        foreach (var mode in new[] { UnixFileMode.UserRead, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute })
        {
            File.SetUnixFileMode(Target, mode);
            Assert.Equal("denied", Error(await Edit(agent, revision)));
            Assert.Equal("aa", File.ReadAllText(Target));
        }
        Assert.Null(Error(await Create(agent, "private")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Join(Root, "private")));
        File.WriteAllText(Path.Join(Root, "wide"), string.Concat(Enumerable.Repeat(new string('é', 128) + "\n", 100)));
        var hits = await Call(agent, "grep", new { root = "r", text = "é" });
        Assert.True(hits.GetProperty("truncated").GetBoolean());
        Assert.InRange(hits.GetProperty("items").GetArrayLength(), 1, 99);
        Assert.True(Encoding.UTF8.GetByteCount(hits.GetRawText()) <= 32768);
    }

    [Fact]
    public async Task RejectBeforePublicationAndCleanUp()
    {
        if (!OperatingSystem.IsLinux()) return;
        var agent = Agent();
        Assert.Equal("not_found", Error(await Create(agent, "missing/file")));
        Assert.Equal("limit_exceeded", Error(await Create(Agent(new(FileBytes: 2)), "a", "aaa")));
        Assert.Equal("limit_exceeded", Error(await Create(Agent(new(ResultBytes: 256)), new string('a', 200))));
        foreach (var mode in new[] { "CREATE", "overwrite", "" })
            Assert.Equal("invalid_argument", Error(await Call(agent, "write_file", new { root = "r", path = "a", mode, content = "" })));
        await Assert.ThrowsAsync<JsonException>(() => Call(agent, "write_file", new { root = "r", path = "a", content = "x" }));
        await Assert.ThrowsAsync<JsonException>(() => Create(agent, "a", new string('a', 65536)));
        Assert.Equal("io_error", Error(await Create(Agent(probe: _ => throw new IOException(Root)), "a")));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(Agent(probe: _ => stop.Cancel()),
            "write_file", new { root = "r", path = "a", mode = "create", content = "x" }, stop.Token));
        Assert.Empty(Directory.GetFiles(Root));
        var race = Agent(probe: _ => File.WriteAllText(Target, "aa"));
        Assert.Equal("conflict", Error(await Create(race, "a")));
        var revision = (await Read(agent)).GetProperty("revision").GetString()!;
        Assert.Equal("conflict", Error(await Edit(Agent(probe: _ => File.WriteAllText(Target, "winner")), revision)));
        Assert.Equal("winner", File.ReadAllText(Target));
        Assert.Equal(Target, Assert.Single(Directory.GetFiles(Root)));
    }
}
