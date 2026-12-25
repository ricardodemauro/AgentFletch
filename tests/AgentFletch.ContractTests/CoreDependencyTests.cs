using System.Text.Json;

namespace AgentFletch.ContractTests;

public class CoreDependencyTests
{
    [Fact]
    public void CoreHasNoRuntimePackageOrProjectDependencies()
    {
        // Read the resolved manifest so even unused package references are visible.
        var manifest = Path.ChangeExtension(typeof(CoreDependencyTests).Assembly.Location, ".deps.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var root = document.RootElement;
        var target = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        var libraries = root.GetProperty("targets").GetProperty(target);
        var core = Assert.Single(libraries.EnumerateObject(),
            library => library.Name.StartsWith("AgentFletch/", StringComparison.Ordinal));

        if (core.Value.TryGetProperty("dependencies", out var dependencies))
        {
            Assert.Empty(dependencies.EnumerateObject());
        }
    }
}
