using System.Reflection;
using System.Runtime.Versioning;

namespace AgentFletch.UnitTests;

public class CoreAssemblyTests
{
    [Fact]
    public void CoreLoadsAsNet10Library()
    {
        var core = Assembly.Load("AgentFletch");

        Assert.Null(core.EntryPoint);
        Assert.Equal(".NETCoreApp,Version=v10.0", core.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName);
    }
}
