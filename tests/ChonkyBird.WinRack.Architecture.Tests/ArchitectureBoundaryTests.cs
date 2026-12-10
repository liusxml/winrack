using System.Collections.Frozen;
using System.Reflection;
using ArchUnitNET.Domain.Extensions;
using ArchUnitNET.Fluent;
using ArchUnitNET.Fluent.Conditions;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using ChonkyBird.WinRack.Cli;
using ChonkyBird.WinRack.Core;
using ChonkyBird.WinRack.Core.Foundation.Errors;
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
    public void CliShouldNotDependOnGuiOnlyOrchestrationServices()
    {
        string[] guiOnlyServiceFullNames =
        [
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.IManagedProfileWriter",
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.ManagedProfileWriter",
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.ITerminalInfraInspector",
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.TerminalInfraInspector",
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.IStarshipPresetApplier",
            "ChonkyBird.WinRack.Core.Orchestration.Terminal.StarshipPresetApplier",
            "ChonkyBird.WinRack.Core.Orchestration.Updates.IAppUpdateCoordinator",
            "ChonkyBird.WinRack.Core.Orchestration.Updates.AppUpdateCoordinator",
            "ChonkyBird.WinRack.Core.Orchestration.Updates.IDetachedSelfUpdateLauncher",
            "ChonkyBird.WinRack.Core.Orchestration.Updates.DetachedSelfUpdateLauncher",
        ];

        var cliTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CliAssembly);
        foreach (var fullName in guiOnlyServiceFullNames)
        {
            cliTypes.Should().NotDependOnAnyTypesThat()
                .HaveFullName(fullName)
                .WithoutRequiringPositiveResults()
                .Check(SolutionArchitecture);
        }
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

    [Fact]
    public void PresentationViewModelsShouldBeSealedAndFreeOfCoordinatorFacades()
    {
        var viewModelTypes = typeof(ChonkyBird.WinRack.Presentation.WinRackPresentationAssembly).Assembly
            .GetTypes()
            .Where(static t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("ViewModel", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(viewModelTypes);
        Assert.All(viewModelTypes, static t =>
        {
            Assert.True(t.IsSealed, $"ViewModel '{t.FullName}' must be sealed.");
            Assert.DoesNotContain("Coordinator", t.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Facade", t.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void AppProjectShouldObeyUnpackagedAndConsoleIsolationRules()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.App");
        var csprojPath = Path.Combine(appDir, "ChonkyBird.WinRack.App.csproj");
        var csprojXml = System.Xml.Linq.XDocument.Load(csprojPath);

        string? ReadProperty(string elementName)
            => csprojXml.Descendants(elementName).Select(static e => e.Value.Trim()).FirstOrDefault();

        Assert.Equal("None", ReadProperty("WindowsPackageType"));
        Assert.Equal("true", ReadProperty("WindowsAppSDKSelfContained"));
        Assert.Equal("resources.pri", ReadProperty("ProjectPriFileName"));

        string[] forbiddenCalls =
        [
            "Console.Write",
            "[DllImport",
            "DateTime.Now",
            "DateTime.UtcNow",
            "DateTimeOffset.Now",
            "DateTimeOffset.UtcNow",
        ];

        foreach (var csFile in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = File.ReadAllText(csFile);
            foreach (var forbidden in forbiddenCalls)
            {
                Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void CoreOrchestrationShouldBeTheOnlyCrossDomainBridge()
    {
        var foundationTypes = ArchRuleDefinition.Types().That()
            .ResideInAssembly(CoreAssembly)
            .And().ResideInNamespaceOrBelow("ChonkyBird.WinRack.Core.Foundation");

        string[] domainOrOrchestrationNamespaces =
        [
            "ChonkyBird.WinRack.Core.Scoop",
            "ChonkyBird.WinRack.Core.Vfox",
            "ChonkyBird.WinRack.Core.Launcher",
            "ChonkyBird.WinRack.Core.Orchestration",
        ];

        foreach (var targetNamespace in domainOrOrchestrationNamespaces)
        {
            var targetTypes = ArchRuleDefinition.Types().That()
                .ResideInAssembly(CoreAssembly)
                .And().ResideInNamespaceOrBelow(targetNamespace);

            foundationTypes.Should().NotDependOnAny(targetTypes)
                .WithoutRequiringPositiveResults()
                .Check(SolutionArchitecture);
        }

        var orchestrationTypes = ArchRuleDefinition.Types().That()
            .ResideInAssembly(CoreAssembly)
            .And().ResideInNamespaceOrBelow("ChonkyBird.WinRack.Core.Orchestration");
        var presentationTypes = ArchRuleDefinition.Types().That().ResideInAssembly(PresentationAssembly);
        var cliTypes = ArchRuleDefinition.Types().That().ResideInAssembly(CliAssembly);

        orchestrationTypes.Should().NotDependOnAny(presentationTypes)
            .WithoutRequiringPositiveResults()
            .Check(SolutionArchitecture);
        orchestrationTypes.Should().NotDependOnAny(cliTypes)
            .WithoutRequiringPositiveResults()
            .Check(SolutionArchitecture);
    }

    [Fact]
    public void CliCommandsShouldBeSealedAndComplete()
    {
        var commandInterface = typeof(Cli.Commands.ICliCommand);
        var commandTypes = CliAssembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && commandInterface.IsAssignableFrom(t))
            .ToArray();

        Assert.NotEmpty(commandTypes);
        Assert.All(commandTypes, static t =>
        {
            Assert.True(t.IsSealed, $"CLI command '{t.FullName}' must be sealed.");
            Assert.Equal("ChonkyBird.WinRack.Cli.Commands", t.Namespace);
        });

        string[] expectedCommandTypeNames =
        [
            "EnvCheckCommand",
            "SummaryCommand",
            "FindCommand",
            "DoctorCommand",
            "LaunchCommand",
            "AppCommand",
            "SdkCommand",
            "RunCommand",
            "JournalCommand",
        ];

        var actualTypeNames = commandTypes.Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var expectedName in expectedCommandTypeNames)
        {
            Assert.Contains(expectedName, actualTypeNames);
        }
    }

    [Fact]
    public void PackagingArtifactsAndSkillGuideShouldRespectReleaseContracts()
    {
        var repoRoot = FindRepositoryRoot();

        var skillPath = Path.Combine(repoRoot, "packaging", "skill", "SKILL.md");
        Assert.True(File.Exists(skillPath), $"Expected packaged SKILL.md at '{skillPath}'.");
        var skillBytes = File.ReadAllBytes(skillPath);
        Assert.False(
            skillBytes is [0xEF, 0xBB, 0xBF, ..],
            "packaging/skill/SKILL.md must not emit a UTF-8 BOM.");
        Assert.True(skillBytes.Length <= 256 * 1024, "packaging/skill/SKILL.md exceeds 256 KB asset budget.");

        var skillText = File.ReadAllText(skillPath);
        string[] requiredSkillTokens =
        [
            "env-check",
            "summary",
            "find",
            "doctor",
            "launch",
            "app install",
            "sdk install",
            "run reconcile",
            "run cleanup-host",
            "journal list",
            "LOCK_BUSY",
            "REQUIRES_INTERACTIVE_GUI"
        ];
        foreach (var token in requiredSkillTokens)
        {
            Assert.Contains(token, skillText, StringComparison.Ordinal);
        }

        // Verify SKILL.md exit-code table rows match every WinRackErrorCode -> CliExitCodes mapping.
        var skillLines = skillText.Split('\n');
        var rowsByExitCode = skillLines
            .Where(static l => l.StartsWith("| `", StringComparison.Ordinal))
            .ToDictionary(
                static l => l.Split('|', StringSplitOptions.TrimEntries)[1].Trim('`'),
                static l => l,
                StringComparer.Ordinal);
        foreach (var errorCode in Enum.GetValues<WinRackErrorCode>())
        {
            var expectedExit = CliExitCodes.FromErrorCode(errorCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var expectedToken = $"`{errorCode.ToCodeString()}`";
            Assert.True(rowsByExitCode.TryGetValue(expectedExit, out var row), $"Missing SKILL.md exit-code row `{expectedExit}`.");
            Assert.Contains(expectedToken, row, StringComparison.Ordinal);
        }

        var scoopManifestPath = Path.Combine(repoRoot, "packaging", "winrack.json");
        Assert.True(File.Exists(scoopManifestPath), $"Expected Scoop manifest at '{scoopManifestPath}'.");
        using var scoopDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(scoopManifestPath));
        var scoopRoot = scoopDoc.RootElement;
        Assert.Equal("Apache-2.0", scoopRoot.GetProperty("license").GetString());
        Assert.Equal("https://winrack.chonkybird.com", scoopRoot.GetProperty("homepage").GetString());
        Assert.Equal("data", scoopRoot.GetProperty("persist").GetString());
        Assert.False(scoopRoot.TryGetProperty("uninstaller", out _), "Scoop manifest must not define uninstaller cleanup.");
        Assert.False(scoopRoot.TryGetProperty("pre_uninstall", out _), "Scoop manifest must not define pre_uninstall cleanup.");
        Assert.False(scoopRoot.TryGetProperty("post_uninstall", out _), "Scoop manifest must not define post_uninstall cleanup.");
        var binEntries = scoopRoot.GetProperty("bin").EnumerateArray().Select(static e => e.GetString()).ToArray();
        Assert.Contains("winrack.exe", binEntries);
        Assert.Contains("WinRack.App.exe", binEntries);

        var issPath = Path.Combine(repoRoot, "packaging", "WinRack.iss");
        Assert.True(File.Exists(issPath), $"Expected Inno Setup script at '{issPath}'.");
        var issText = File.ReadAllText(issPath);
        Assert.Contains("PrivilegesRequired=lowest", issText, StringComparison.Ordinal);
        Assert.Contains("AppPublisherURL=https://winrack.chonkybird.com", issText, StringComparison.Ordinal);
        Assert.Contains("AddToWinRack", issText, StringComparison.Ordinal);
        Assert.DoesNotContain("PATHEXT", issText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CurrentVersion\\Run", issText, StringComparison.OrdinalIgnoreCase);

        var appCsprojText = File.ReadAllText(Path.Combine(repoRoot, "src", "ChonkyBird.WinRack.App", "ChonkyBird.WinRack.App.csproj"));
        Assert.Contains("RemoveUnneededPublishDiagnosticBinaries", appCsprojText, StringComparison.Ordinal);
        Assert.Contains("PruneUnusedWinUiMuiLocales", appCsprojText, StringComparison.Ordinal);
        Assert.Contains(@"Assets\SKILL.md", appCsprojText, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(repoRoot, "scripts", "publish.ps1")));
        Assert.True(File.Exists(Path.Combine(repoRoot, ".github", "workflows", "release.yml")));
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "src")) &&
                Directory.Exists(Path.Combine(current.FullName, "tests")) &&
                File.Exists(Path.Combine(current.FullName, "AGENTS.md")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the WinRack repository root.");
    }
}
