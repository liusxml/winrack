using Xunit;

namespace ChonkyBird.WinRack.Cli.Tests;

public sealed class ProjectSetupSmokeTests
{
    [Fact]
    public void CliAssemblyShouldExposeExpectedAssemblyName()
    {
        Assert.Equal("winrack", typeof(Cli.Program).Assembly.GetName().Name);
    }
}
