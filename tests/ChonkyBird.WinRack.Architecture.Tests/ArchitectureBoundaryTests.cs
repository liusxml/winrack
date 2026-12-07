using System.Reflection;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using ChonkyBird.WinRack.Core;
using ChonkyBird.WinRack.Presentation;
using Xunit;

namespace ChonkyBird.WinRack.Architecture.Tests;

public sealed class ArchitectureBoundaryTests
{
    private static readonly Assembly CoreAssembly = WinRackCoreAssembly.Assembly;
    private static readonly Assembly PresentationAssembly = WinRackPresentationAssembly.Assembly;
    private static readonly Assembly CliAssembly = typeof(Cli.Program).Assembly;

    private static readonly ArchUnitNET.Domain.Architecture SolutionArchitecture = new ArchLoader()
        .LoadAssemblies(CoreAssembly, PresentationAssembly, CliAssembly)
        .Build();

    [Fact]
    public void CoreShouldNotReferenceForbiddenAssemblies()
    {
        string[] forbidden =
        [
            "Microsoft.WinUI",
            "Microsoft.WindowsAppRuntime",
            "CommunityToolkit.Mvvm",
            "ChonkyBird.WinRack.Presentation",
            "ChonkyBird.WinRack.Cli",
            "WinRack.App",
        ];

        AssertNoForbiddenReferences(CoreAssembly, forbidden);

        var coreTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CoreAssembly);
        var presentationTypes = ArchRuleDefinition.Types().That().ResideInAssembly(PresentationAssembly);
        var cliTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CliAssembly);

        coreTypes.Should().NotDependOnAny(presentationTypes).Check(SolutionArchitecture);
        coreTypes.Should().NotDependOnAny(cliTypes).Check(SolutionArchitecture);
    }

    [Fact]
    public void PresentationShouldNotReferenceForbiddenAssemblies()
    {
        string[] forbidden =
        [
            "Microsoft.WinUI",
            "Microsoft.WindowsAppRuntime",
            "ChonkyBird.WinRack.Cli",
            "WinRack.App",
        ];

        AssertNoForbiddenReferences(PresentationAssembly, forbidden);

        var presentationTypes = ArchRuleDefinition.Types().That().ResideInAssembly(PresentationAssembly);
        var cliTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CliAssembly);

        presentationTypes.Should().NotDependOnAny(cliTypes).Check(SolutionArchitecture);
    }

    [Fact]
    public void CliShouldNotReferenceForbiddenAssemblies()
    {
        string[] forbidden =
        [
            "Microsoft.WinUI",
            "Microsoft.WindowsAppRuntime",
            "CommunityToolkit.Mvvm",
            "ChonkyBird.WinRack.Presentation",
            "WinRack.App",
        ];

        AssertNoForbiddenReferences(CliAssembly, forbidden);

        var cliTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CliAssembly);
        var presentationTypes = ArchRuleDefinition.Types().That().ResideInAssembly(PresentationAssembly);

        cliTypes.Should().NotDependOnAny(presentationTypes).Check(SolutionArchitecture);
    }

    private static void AssertNoForbiddenReferences(Assembly assembly, string[] forbiddenPrefixes)
    {
        var referencedNames = assembly.GetReferencedAssemblies()
            .Select(static reference => reference.Name ?? string.Empty)
            .ToArray();

        var violations = referencedNames
            .Where(name => forbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }
}
