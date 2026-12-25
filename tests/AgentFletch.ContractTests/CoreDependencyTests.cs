using System.Text.Json;

namespace AgentFletch.ContractTests;

public class CoreDependencyTests
{
    [Fact]
    public void CoreResolvesOnlyTheModelAbstractionsPackage()
    {
        // Check the core restore graph, including private, unused and transitive references.
        var manifest = Path.Combine(AppContext.BaseDirectory, "core.assets.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
        var library = Assert.Single(document.RootElement.GetProperty("libraries").EnumerateObject());
        Assert.Equal("package", library.Value.GetProperty("type").GetString());
        Assert.Equal("Microsoft.Extensions.AI.Abstractions", library.Name.Split('/')[0]);
    }
}
