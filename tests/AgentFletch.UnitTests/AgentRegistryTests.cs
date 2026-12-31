using System.Text;
using AgentFletch.UnitTests.TestSupport;

namespace AgentFletch.UnitTests;

public class AgentRegistryTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly ScriptedChatClient _model = new();

    public void Dispose()
    {
        _model.Dispose();
        _folder.Delete(true);
    }

    private string Root(string name) => _folder.CreateSubdirectory(name).FullName;

    private static string Skill(string root, string name, string body)
    {
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "SKILL.md");
        File.WriteAllText(file, body);
        return file;
    }

    [Theory]
    [InlineData(0xD800, false)]
    [InlineData(0xDC00, false)]
    [InlineData(0xD800, true)]
    [InlineData(0xDC00, true)]
    public void RejectsUnpairedSurrogatesAtRegistration(int codeUnit, bool grant)
    {
        var malformed = "a" + (char)codeUnit;
        var definition = new AgentDefinition(grant ? "lead" : malformed, "", _model);
        Assert.ThrowsAny<ArgumentException>(() => new AgentRegistration(definition, grant ? [malformed] : []));
    }

    [Fact]
    public void RegistrySnapshotsDirectGrantsAndWorkspaceOnly()
    {
        var targets = new List<string> { "A", "b" };
        var shares = new List<string> { Path.Combine(_folder.FullName, "shared", ".") };
        var missing = Path.Combine(_folder.FullName, "missing");
        var workspace = new AgentWorkspace(missing, shares);
        var lead = new AgentRegistration(new("A", "", _model), targets, workspace: workspace);
        var agents = new List<AgentRegistration> { lead, new(new("b", "", _model), ["a"]), new(new("a", "", _model)) };
        var registry = new AgentRegistry(agents);
        targets.Add("a");
        shares.Clear();
        agents.Clear();

        Assert.True(registry.TryResolveTarget("A", "A", out var self));
        Assert.Same(lead, self);
        Assert.Equal(Path.Combine(_folder.FullName, "shared"), Assert.Single(self.Workspace!.SharedRoots));
        Assert.Equal(missing, self.Workspace.Root);
        Assert.False(Directory.Exists(missing));
        Assert.True(registry.TryResolveTarget("A", "b", out var target));
        Assert.Null(target.Workspace);
        Assert.Empty(target.Definition.Tools);
        foreach (var (source, id) in new[] { ("A", "a"), ("b", "A"), ("a", "a"), ("unknown", "b"), ("A", "B") })
        {
            Assert.False(registry.TryResolveTarget(source, id, out var denied));
            Assert.Null(denied);
        }
        Assert.Throws<KeyNotFoundException>(() => registry.Get("unknown"));
    }

    [Fact]
    public void RejectsInvalidGrantsAndPaths()
    {
        var agent = new AgentDefinition("a", "", _model);
        Assert.Throws<ArgumentException>(() => new AgentRegistry([new(agent), new(agent)]));
        Assert.Throws<ArgumentException>(() => new AgentRegistry([new(agent, ["A"])]));
        Assert.Throws<ArgumentException>(() => new AgentRegistration(agent, ["a", "a"]));
        Assert.Throws<ArgumentException>(() => new AgentRegistration(agent, [" "]));
        Assert.Throws<ArgumentException>(() => new AgentRegistration(agent, allowedSkills: ["s", "s"]));
        foreach (var id in new[] { "", " ", ".", "..", "../x", "x/y", "x\\y", "/x", "c:x", "x.", "x\0", "x\ud800" })
            Assert.ThrowsAny<ArgumentException>(() => new AgentRegistration(agent, allowedSkills: [id]));
        foreach (var path in new[] { "relative", "", " ", Path.Combine(_folder.FullName, "..", "outside") })
        {
            Assert.ThrowsAny<ArgumentException>(() => new AgentWorkspace(path));
            Assert.ThrowsAny<ArgumentException>(() => new AgentWorkspace(sharedRoots: [path]));
            Assert.ThrowsAny<ArgumentException>(() => new AgentRegistration(agent, skillRoot: path));
            Assert.ThrowsAny<ArgumentException>(() => new AgentRegistry([new(agent)], path));
        }
        Assert.Throws<ArgumentException>(() => new AgentWorkspace(_folder.FullName, [Path.Combine(_folder.FullName, ".")]));
    }

    [Fact]
    public void RestrictedOverridesGlobalAndSelectionsAreStableAndOptIn()
    {
        var global = Root("global");
        var local = Root("local");
        Skill(global, "z", "general");
        File.WriteAllText(Skill(global, "A", ""), "first", Encoding.UTF8);
        Skill(global, "unused", "\0");
        var file = Skill(local, "z", "private");
        var original = new AgentDefinition("lead", "base", _model);
        var skills = new List<string> { "z", "A" };
        var lead = new AgentRegistration(original, allowedSkills: skills, skillRoot: local);
        skills.Clear();
        var registry = new AgentRegistry([lead, new(new("other", "", _model), allowedSkills: ["z"]),
            new(new("empty", "unchanged", _model))], global);
        var selected = registry.Get("lead");
        Assert.Equal("base\n\n## Skill: A\nfirst\n\n## Skill: z\nprivate", selected.Definition.Instructions);
        Assert.Equal("base", original.Instructions);
        Assert.Equal("\n\n## Skill: z\ngeneral", registry.Get("other").Definition.Instructions);
        Assert.Equal("unchanged", registry.Get("empty").Definition.Instructions);
        Assert.Equal(selected.Definition.Instructions, new AgentRegistry([selected], global).Get("lead").Definition.Instructions);
        Assert.Same(original, new AgentRegistry([new(selected.Definition)]).Get("lead").Definition);
        File.WriteAllText(file, "changed");
        Assert.EndsWith("private", registry.Get("lead").Definition.Instructions);
        Assert.EndsWith("changed", new AgentRegistry([lead], global).Get("lead").Definition.Instructions);
    }

    [Theory]
    [InlineData("")]
    [InlineData("base")]
    public void InvalidRestrictedSelectionNeverFallsBackOrCallsModel(string instructions)
    {
        var global = Root("global");
        var local = Root("local");
        Skill(global, "s", "public");
        var budget = Encoding.UTF8.GetByteCount(new AgentIdentity("a", "a").Compose(instructions + "\n\n## Skill: s\né"));
        var definition = new AgentDefinition("a", instructions, _model, limits: new(maxContextBytes: budget));
        AgentRegistry Load(string id = "s") => new([new(definition, allowedSkills: [id], skillRoot: local)], global);
        Assert.Throws<InvalidDataException>(() => Load("S"));
        Directory.CreateDirectory(Path.Combine(local, "s"));
        Assert.Throws<InvalidDataException>(() => Load());
        var path = Skill(local, "s", "");
        Assert.Throws<InvalidDataException>(() => Load());
        File.WriteAllText(path, " ");
        Assert.Throws<InvalidDataException>(() => Load());
        File.WriteAllBytes(path, [0xc3, 0x28]);
        Assert.Throws<DecoderFallbackException>(() => Load());
        File.WriteAllText(path, "😀");
        Assert.Throws<InvalidDataException>(() => Load());
        File.WriteAllText(path, "é");
        Assert.Equal(budget, Encoding.UTF8.GetByteCount(Load().Get("a").Definition.SystemInstructions));
        Assert.Empty(_model.Requests);
    }

    [Fact]
    public void RejectsSelectedDirectoryAndFileLinks()
    {
        var root = Root("skills");
        var file = Skill(root, "original", "secret");
        Directory.CreateSymbolicLink(Path.Combine(root, "alias"), Path.GetDirectoryName(file)!);
        File.CreateSymbolicLink(Path.Combine(Root("skills/file"), "SKILL.md"), file);
        foreach (var id in new[] { "alias", "file" })
            Assert.Throws<InvalidDataException>(() => new AgentRegistry(
                [new(new("lead", "", _model), allowedSkills: [id])], root));
    }
}
