using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class ProjectSetupSmokeTests
{
    [Fact]
    public void PresentationAssemblyShouldExposeExpectedAssemblyName()
    {
        Assert.Equal("ChonkyBird.WinRack.Presentation", WinRackPresentationAssembly.Assembly.GetName().Name);
    }
}
