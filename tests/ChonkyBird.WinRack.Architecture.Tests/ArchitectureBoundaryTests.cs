using System.Collections.Frozen;
using System.Reflection;
using ArchUnitNET.Domain.Extensions;
using ArchUnitNET.Fluent;
using ArchUnitNET.Fluent.Conditions;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using ChonkyBird.WinRack.Core;
using ChonkyBird.WinRack.Presentation;
using Xunit;
using IType = ArchUnitNET.Domain.IType;

namespace ChonkyBird.WinRack.Architecture.Tests;

public sealed class ArchitectureBoundaryTests
{
    private static readonly Assembly CoreAssembly = WinRackCoreAssembly.Assembly;
    private static readonly Assembly PresentationAssembly = WinRackPresentationAssembly.Assembly;
    private static readonly Assembly CliAssembly = typeof(Cli.Program).Assembly;

    private static readonly ArchUnitNET.Domain.Architecture SolutionArchitecture = new ArchLoader()
        .LoadAssemblies(CoreAssembly, PresentationAssembly, CliAssembly)
        .Build();

    private static readonly FrozenSet<string> AllowedCoreConsoleErrorWiringTypes = FrozenSet.ToFrozenSet(
        [
            "ChonkyBird.WinRack.Core.DependencyInjection.CoreServiceCollectionExtensions",
            "ChonkyBird.WinRack.Core.Foundation.Elevation.ElevationHelper",
        ],
        StringComparer.Ordinal);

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

    [Fact]
    public void CoreDomainsShouldNotDependOnEachOther()
    {
        string[] domainNamespaces =
        [
            "ChonkyBird.WinRack.Core.Scoop",
            "ChonkyBird.WinRack.Core.Vfox",
            "ChonkyBird.WinRack.Core.Launcher",
        ];

        foreach (var sourceNamespace in domainNamespaces)
        {
            var sourceTypes = ArchRuleDefinition.Types().That()
                .ResideInAssembly(CoreAssembly)
                .And().ResideInNamespaceOrBelow(sourceNamespace);

            foreach (var targetNamespace in domainNamespaces)
            {
                if (string.Equals(sourceNamespace, targetNamespace, StringComparison.Ordinal))
                {
                    continue;
                }

                var targetTypes = ArchRuleDefinition.Types().That()
                    .ResideInAssembly(CoreAssembly)
                    .And().ResideInNamespaceOrBelow(targetNamespace);

                sourceTypes.Should().NotDependOnAny(targetTypes)
                    .WithoutRequiringPositiveResults()
                    .Check(SolutionArchitecture);
            }
        }
    }

    [Fact]
    public void NonCliAssembliesShouldNotCallConsoleWrite()
    {
        var presentationTypes = ArchRuleDefinition.Types().That().ResideInAssembly(PresentationAssembly);
        presentationTypes.Should().NotDependOnAnyTypesThat()
            .HaveFullName("System.Console")
            .WithoutRequiringPositiveResults()
            .Check(SolutionArchitecture);

        var nonCliTypes = ArchRuleDefinition.Types().That()
            .ResideInAssembly(CoreAssembly)
            .Or().ResideInAssembly(PresentationAssembly);

        nonCliTypes.Should()
            .FollowCustomCondition(
                ValidateNoDisallowedConsoleCalls,
                "only ChonkyBird.WinRack.Cli may write to System.Console")
            .WithoutRequiringPositiveResults()
            .Check(SolutionArchitecture);

        // Positive sanity assertion: verify the ArchUnitNET loader observes System.Console calls in CliAssembly.
        var cliAssemblyName = CliAssembly.GetName().Name;
        var cliCallsConsole = SolutionArchitecture.MethodMembers
            .Where(member => string.Equals(member.Assembly.Name, cliAssemblyName, StringComparison.Ordinal))
            .SelectMany(member => member.GetCalledMethods())
            .Any(called => string.Equals(called.DeclaringType.FullName, "System.Console", StringComparison.Ordinal));
        Assert.True(cliCallsConsole);
    }

    private static ConditionResult ValidateNoDisallowedConsoleCalls(IType type)
    {
        var coreAssemblyName = CoreAssembly.GetName().Name;
        foreach (var member in type.Members)
        {
            foreach (var called in member.GetCalledMethods())
            {
                if (!string.Equals(called.DeclaringType.FullName, "System.Console", StringComparison.Ordinal))
                {
                    continue;
                }

                var isAllowedGetError =
                    string.Equals(type.Assembly.Name, coreAssemblyName, StringComparison.Ordinal) &&
                    (string.Equals(called.Name, "get_Error", StringComparison.Ordinal) ||
                     called.Name.StartsWith("get_Error(", StringComparison.Ordinal)) &&
                    AllowedCoreConsoleErrorWiringTypes.Contains(type.FullName);

                if (isAllowedGetError)
                {
                    continue;
                }

                return new ConditionResult(type, pass: false, $"member '{member.Name}' calls forbidden System.Console member '{called.FullName}'");
            }
        }

        return new ConditionResult(type, pass: true);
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
