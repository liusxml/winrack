using Xunit;

namespace ChonkyBird.WinRack.Core.Tests;

public sealed class ProjectSetupSmokeTests
{
    [Fact]
    public void CoreAssemblyShouldExposeExpectedAssemblyName()
    {
        Assert.Equal("ChonkyBird.WinRack.Core", WinRackCoreAssembly.Assembly.GetName().Name);
    }
}
