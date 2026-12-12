using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Launching;
using ChonkyBird.WinRack.Core.Orchestration.Routing;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ProcessOutputLine = ChonkyBird.WinRack.Core.Foundation.Execution.ProcessOutputLine;

namespace ChonkyBird.WinRack.Core.Tests.Orchestration;

public sealed class OrchestrationAndSecurityTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Theory]
    [InlineData("java", true, "java")]
    [InlineData("main/openjdk21", true, "java")]
    [InlineData("versions/temurin17-jdk", true, "java")]
    [InlineData("zulu-21", true, "java")]
    [InlineData("corretto11", true, "java")]
    [InlineData("graalvm", true, "java")]
    [InlineData("nodejs-lts", true, "nodejs")]
    [InlineData("node", true, "nodejs")]
    [InlineData("python", true, "python")]
    [InlineData("python312", true, "python")]
    [InlineData("go", true, "golang")]
    [InlineData("golang", true, "golang")]
    [InlineData("flutter", true, "flutter")]
    [InlineData("maven", true, "maven")]
    [InlineData("gradle", true, "gradle")]
    [InlineData("dotnet-sdk", true, "dotnet")]
    [InlineData("main/ripgrep", false, null)]
    [InlineData("7zip", false, null)]
    [InlineData("git", false, null)]
    [InlineData("notepad", false, null)]
    public void PackageDomainClassifierRoutesRuntimesOnlyOnInstall(
        string packageSpec,
        bool expectedRuntime,
        string? expectedSdk)
    {
        var install = PackageDomainClassifier.Classify(packageSpec, ScoopPackageOperation.Install);
        Assert.Equal(expectedRuntime, install.IsManagedRuntime);
        Assert.Equal(expectedSdk, install.SuggestedVfoxSdk);
        Assert.Equal(expectedRuntime, install.ShouldIntercept);
        Assert.Equal(expectedRuntime ? WinRackErrorCode.SdkManagedByVfox : WinRackErrorCode.None, install.ErrorCode);

        var installValidation = PackageDomainClassifier.ValidateOperation(packageSpec, ScoopPackageOperation.Install);
        if (expectedRuntime)
        {
            Assert.True(installValidation.TryGetFailure(out var failure));
            Assert.Equal(WinRackErrorCode.SdkManagedByVfox, failure.Code);
            Assert.NotNull(failure.Parameters);
            Assert.Equal(expectedSdk, failure.Parameters["suggestedSdk"]);

            var overrideResult = PackageDomainClassifier.ValidateOperation(packageSpec, ScoopPackageOperation.Install, allowManualOverride: true);
            Assert.True(overrideResult.TryGetSuccess(out var overrideClassification));
            Assert.Equal(expectedRuntime, overrideClassification.IsManagedRuntime);
            Assert.False(overrideClassification.ShouldIntercept);
            Assert.Equal(WinRackErrorCode.None, overrideClassification.ErrorCode);
            Assert.Null(overrideClassification.Message);
        }
        else
        {
            Assert.True(installValidation.IsSuccess);
        }

        // Update and Uninstall MUST always bypass runtime interception so conflicting Scoop runtimes can be removed cleanly.
        var update = PackageDomainClassifier.ValidateOperation(packageSpec, ScoopPackageOperation.Update);
        var uninstall = PackageDomainClassifier.ValidateOperation(packageSpec, ScoopPackageOperation.Uninstall);
        Assert.True(update.TryGetSuccess(out var updateValue));
        Assert.True(uninstall.TryGetSuccess(out var uninstallValue));
        Assert.False(updateValue.ShouldIntercept);
        Assert.False(uninstallValue.ShouldIntercept);
        Assert.Equal(expectedSdk, PackageDomainClassifier.TryResolveSuggestedVfoxSdk(packageSpec));
    }

    [Fact]
    public void PackageDomainClassifierRejectsEmptyAndInvalidEnumValues()
    {
        var emptyResult = PackageDomainClassifier.ValidateOperation("   ", ScoopPackageOperation.Install);
        Assert.True(emptyResult.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, failure.Code);

        Assert.Null(PackageDomainClassifier.TryResolveSuggestedVfoxSdk(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PackageDomainClassifier.Classify("ripgrep", (ScoopPackageOperation)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PackageDomainClassifier.ValidateOperation("ripgrep", (ScoopPackageOperation)999));
    }

    [Fact]
    public void HeadlessPolicyGuardVerifiesGitOriginsBlocksForgedBucketsAndEnforcesL3Boundaries()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var roots = new ScoopRootResolution(scoopRoot, ScoopRootSource.CustomSetting, UserRootExists: true, GlobalRoot: null, GlobalRootExists: false);

        CreateScoopBucketWithGitOrigin(scoopRoot, "main", "https://github.com/ScoopInstaller/Main.git", ["ripgrep", "openjdk21"]);
        CreateScoopBucketWithGitOrigin(scoopRoot, "extras", "https://github.com/ScoopInstaller/Extras", ["vscode"]);
        CreateScoopBucketWithGitOrigin(scoopRoot, "versions", "https://github.com/ScoopInstaller/Versions.git", ["python312"]);
        CreateScoopBucketWithGitOrigin(scoopRoot, "thirdparty", "https://github.com/someone/custom-bucket.git", ["customcli"]);

        // Valid official buckets pass origin check and resolve unqualified packages canonically.
        Assert.True(HeadlessPolicyGuard.IsOfficialBucketName("main"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketName("thirdparty"));
        Assert.True(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "https://github.com/ScoopInstaller/Main"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "https://github.com/ScoopInstaller/Extras.git"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "http://github.com/ScoopInstaller/Main.git"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "git@github.com:ScoopInstaller/Main.git"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "https://tok@github.com/ScoopInstaller/Main.git"));
        Assert.False(HeadlessPolicyGuard.IsOfficialBucketOriginUrl("main", "https://github.com/fork/Main.git"));

        var mainVerify = HeadlessPolicyGuard.VerifyOfficialBucketOrigin("main", roots);
        Assert.True(mainVerify.TryGetSuccess(out var verifiedMain));
        Assert.Equal("main", verifiedMain.BucketName);

        var unqualifiedDecision = HeadlessPolicyGuard.EvaluateAppInstall("ripgrep", null, roots);
        Assert.True(unqualifiedDecision.TryGetSuccess(out var rgDecision));
        Assert.Equal("main/ripgrep", rgDecision.CanonicalPackageSpec);

        var qualifiedExtras = HeadlessPolicyGuard.EvaluateAppInstall("extras/vscode", null, roots);
        Assert.True(qualifiedExtras.TryGetSuccess(out var vscodeDecision));
        Assert.Equal("extras/vscode", vscodeDecision.CanonicalPackageSpec);

        // Stale catalog entry whose manifest does not exist on disk MUST fail validation even when official bucket origin is valid.
        var staleCatalog = new ScoopCatalogSnapshot(
            sandbox.TimeProvider.GetUtcNow(),
            [],
            [new ScoopCatalogEntry("main", "staleapp", "1.0.0", "stale manifest not on disk", "https://example.invalid", "MIT", "64bit", false)],
            false);
        Assert.Equal(
            WinRackErrorCode.ValidationFailed,
            GetFailureCode(HeadlessPolicyGuard.EvaluateAppInstall("staleapp", null, roots, catalog: staleCatalog)));

        var guard = new HeadlessPolicyGuard();

        // Runtime app install intercepted -> SdkManagedByVfox; Update and Uninstall allowed.
        var runtimeInstall = HeadlessPolicyGuard.EvaluateAppInstall("main/openjdk21", null, roots);
        Assert.True(runtimeInstall.TryGetFailure(out var runtimeFailure));
        Assert.Equal(WinRackErrorCode.SdkManagedByVfox, runtimeFailure.Code);
        Assert.True(guard.EvaluateAppUpdate("openjdk21", null, roots).IsSuccess);
        Assert.True(HeadlessPolicyGuard.EvaluateAppUninstall("openjdk21", null).IsSuccess);

        // Forbidden L3 install/uninstall flags blocked -> RequiresInteractiveGui (case-insensitive mapping).
        foreach (var forbiddenFlag in new[] { "-g", "--global", "--GLOBAL", "-p", "--purge", "-s", "--skip-hash-check" })
        {
            var flagInstall = HeadlessPolicyGuard.EvaluateAppInstall("main/ripgrep", [forbiddenFlag], roots);
            Assert.True(flagInstall.TryGetFailure(out var flagFail));
            Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, flagFail.Code);
            if (string.Equals(forbiddenFlag, "--GLOBAL", StringComparison.Ordinal))
            {
                Assert.NotNull(flagFail.Parameters);
                Assert.Equal(nameof(HeadlessL3Operation.GlobalScopeMutation), flagFail.Parameters["operation"]);
            }
        }

        var flagUninstall = HeadlessPolicyGuard.EvaluateAppUninstall("openjdk21", ["--purge"]);
        Assert.True(flagUninstall.TryGetFailure(out var uninstallFlagFail));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, uninstallFlagFail.Code);

        // Third-party bucket direct and unqualified blocked -> RequiresInteractiveGui.
        var thirdPartyDirect = HeadlessPolicyGuard.EvaluateAppInstall("thirdparty/customcli", null, roots);
        Assert.True(thirdPartyDirect.TryGetFailure(out var tpFail));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, tpFail.Code);

        var thirdPartyUnqualified = HeadlessPolicyGuard.EvaluateAppInstall("customcli", null, roots);
        Assert.True(thirdPartyUnqualified.TryGetFailure(out var tpUnqFail));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, tpUnqFail.Code);

        // Forged 'main' bucket (pointing to attacker fork OR missing .git) MUST fail with RequiresInteractiveGui.
        CreateScoopBucketWithGitOrigin(scoopRoot, "main", "https://github.com/attacker/Main.git", ["ripgrep"]);
        var forgedOrigin = HeadlessPolicyGuard.VerifyOfficialBucketOrigin("main", roots);
        Assert.True(forgedOrigin.TryGetFailure(out var forgedFailure));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, forgedFailure.Code);

        var forgedUnqualified = HeadlessPolicyGuard.EvaluateAppInstall("ripgrep", null, roots);
        Assert.True(forgedUnqualified.TryGetFailure(out var forgedUnqFailure));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, forgedUnqFailure.Code);

        Directory.Delete(Path.Combine(scoopRoot, "buckets", "main", ".git"), recursive: true);
        var noGitOrigin = HeadlessPolicyGuard.VerifyOfficialBucketOrigin("main", roots);
        Assert.True(noGitOrigin.TryGetFailure(out var noGitFailure));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, noGitFailure.Code);

        // Self-update inside Scoop WinRack dir -> SelfUpdateRequiresExternalShell; outside allowed.
        var selfExeInScoop = Path.Combine(scoopRoot, "apps", "winrack", "current", "winrack.exe");
        var selfUpdateBlocked = guard.EvaluateAppUpdate("winrack", null, roots, selfExeInScoop);
        Assert.True(selfUpdateBlocked.TryGetFailure(out var selfFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, selfFail.Code);
        Assert.True(guard.EvaluateAppUpdate("*", null, roots, selfExeInScoop).TryGetFailure(out var bulkSelfFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, bulkSelfFail.Code);
        Assert.True(guard.EvaluateAppUpdate("winrack", null, roots, Path.Combine(sandbox.AppDirectory, "winrack.exe")).IsSuccess);

        // Shortcut removal allows only ScoopManaged; rejects UserCustom.
        var userCustom = new ShortcutEntry(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "mytool",
            ShortcutOwner.UserCustom,
            null,
            null,
            ShortcutTargetKind.Executable,
            @"C:\Tools\mytool.exe",
            null,
            null,
            null,
            sandbox.TimeProvider.GetUtcNow());
        var scoopManaged = userCustom with
        {
            Owner = ShortcutOwner.ScoopManaged,
            ScoopScope = ShortcutScoopScope.User,
            ScoopAppName = "ripgrep",
        };
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, GetFailureCode(HeadlessPolicyGuard.EvaluateShortcutRemoval(userCustom)));
        Assert.True(HeadlessPolicyGuard.EvaluateShortcutRemoval(scoopManaged).IsSuccess);

        // SDK install validates exact version and fails closed when official plugin catalog is unavailable (null).
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(HeadlessPolicyGuard.EvaluateSdkInstall("nodejs", "22.11.0", officialPlugins: null)));
        var plugins = new VfoxPluginInfo[] { new("nodejs"), new("java") };
        Assert.True(HeadlessPolicyGuard.EvaluateSdkInstall("nodejs", "22.11.0", plugins).IsSuccess);
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(HeadlessPolicyGuard.EvaluateSdkInstall("nodejs", "latest", plugins)));
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(HeadlessPolicyGuard.EvaluateSdkInstall("nodejs", "22.*", plugins)));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, GetFailureCode(HeadlessPolicyGuard.EvaluateSdkInstall("custom-sdk", "1.0.0", plugins)));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, GetFailureCode(HeadlessPolicyGuard.RejectL3Operation(HeadlessL3Operation.JournalRollback)));

        // WINRACK_HOME without WINRACK_ALLOW_CUSTOM_HOME=1 is ignored cleanly.
        var unpermittedProvider = sandbox.CreatePathProvider(allowCustomHome: false);
        Assert.Equal(Path.Combine(sandbox.UserProfileDirectory, ".winrack"), unpermittedProvider.DataRoot);
    }

    [Fact]
    public async Task PathConflictAnalyzerDetectsShadowingInEffectivePathOrderAndMergesVfoxDoctor()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        var sysToolsDir = Path.Combine(sandbox.RootDirectory, "sys-tools");
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopCurrent = Path.Combine(scoopRoot, "apps", "scoop", "current");
        var scoopShimsDir = Path.Combine(scoopRoot, "shims");
        var vfoxHomeDir = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var vfoxSdkBinDir = Path.Combine(vfoxHomeDir, "sdks", "nodejs", "current");
        var vfoxPythonDir = Path.Combine(vfoxHomeDir, "sdks", "python");
        var windowsAppsDir = Path.Combine(sandbox.RootDirectory, "WindowsApps");
        var runDir = pathProvider.RunDirectory;

        Directory.CreateDirectory(sysToolsDir);
        Directory.CreateDirectory(scoopCurrent);
        Directory.CreateDirectory(scoopShimsDir);
        Directory.CreateDirectory(vfoxSdkBinDir);
        Directory.CreateDirectory(vfoxPythonDir);
        Directory.CreateDirectory(windowsAppsDir);
        Directory.CreateDirectory(runDir);

        await File.WriteAllTextAsync(Path.Combine(sysToolsDir, "node.exe"), "sys-node", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(vfoxSdkBinDir, "node.exe"), "vfox-node", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(vfoxPythonDir, "python.exe"), "vfox-python", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(windowsAppsDir, "python.exe"), "store-stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(scoopShimsDir, "rg.cmd"), "scoop-rg", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(runDir, "rg.lnk"), "winrack-rg", Utf8NoBom, ct);

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = $"{sysToolsDir};{vfoxSdkBinDir};{vfoxPythonDir};{scoopShimsDir};{runDir};{windowsAppsDir}",
            ["PATHEXT"] = ".EXE;.CMD;.BAT;.LNK",
            ["SCOOP"] = scoopRoot,
            ["VFOX_HOME"] = vfoxHomeDir,
        };

        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var vfoxResolver = new VfoxPathResolver(
            new FakeProcessRunner(),
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);

        var fakeVfox = new FakeVfoxService
        {
            NextDoctorReport = new VfoxDoctorReport(
                Healthy: false,
                Issues:
                [
                    new VfoxDoctorIssue("path.shadowed:nodejs", VfoxDoctorSeverity.Warning, "node shadowed", SdkName: "nodejs", Ignored: true),
                    new VfoxDoctorIssue("sdk.drift", VfoxDoctorSeverity.Warning, "flutter modified", SdkName: "flutter", IsSdkDrift: true),
                ],
                RawOutput: "{}",
                ParsedFromJson: true),
        };

        var analyzer = new PathConflictAnalyzer(
            pathProvider,
            scoopResolver,
            vfoxResolver,
            freshProvider,
            fakeVfox,
            settingsStore,
            sandbox.TimeProvider,
            () => envVars);

        var analyzeResult = await analyzer.AnalyzeAsync(["rg"], ct);
        Assert.True(analyzeResult.TryGetSuccess(out var report));
        Assert.Equal(6, report.EffectivePathEntries.Count);
        Assert.Equal(PathEntryOrigin.SystemOrUser, report.EffectivePathEntries[0].Origin);
        Assert.Equal(PathEntryOrigin.VfoxManaged, report.EffectivePathEntries[1].Origin);
        Assert.Equal(PathEntryOrigin.VfoxManaged, report.EffectivePathEntries[2].Origin);
        Assert.Equal(PathEntryOrigin.ScoopShims, report.EffectivePathEntries[3].Origin);
        Assert.Equal(PathEntryOrigin.WinRackRun, report.EffectivePathEntries[4].Origin);
        Assert.Equal(PathEntryOrigin.SystemOrUser, report.EffectivePathEntries[5].Origin);

        // Managed vfox python winning ahead of WindowsApps stub is healthy, not a shadow conflict.
        Assert.DoesNotContain(report.Conflicts, static c => string.Equals(c.CommandName, "python", StringComparison.OrdinalIgnoreCase));

        var nodeConflict = Assert.Single(report.Conflicts, c => string.Equals(c.CommandName, "node", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(PathEntryOrigin.SystemOrUser, nodeConflict.WinningEntry.Origin);
        Assert.Equal(PathEntryOrigin.VfoxManaged, Assert.Single(nodeConflict.ShadowedEntries).Origin);
        Assert.True(nodeConflict.InvolvesVfox);
        Assert.True(nodeConflict.IsIgnoredByVfox);

        var rgConflict = Assert.Single(report.Conflicts, c => string.Equals(c.CommandName, "rg", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(PathEntryOrigin.ScoopShims, rgConflict.WinningEntry.Origin);
        Assert.True(rgConflict.InvolvesScoop);
        Assert.True(rgConflict.InvolvesWinRackRun);
        Assert.False(rgConflict.IsIgnoredByVfox);

        Assert.Equal(2, report.VfoxDoctorIssues.Count);
        Assert.Null(report.VfoxUnavailableReason);

        // Without IVfoxService, PATH shadow conflicts still work and surface VfoxUnavailableReason cleanly.
        var analyzerNoVfox = new PathConflictAnalyzer(
            pathProvider,
            scoopResolver,
            vfoxResolver,
            freshProvider,
            vfoxService: null,
            settingsStore: settingsStore,
            timeProvider: sandbox.TimeProvider,
            environmentOverride: () => envVars);

        var noVfoxResult = await analyzerNoVfox.AnalyzeAsync(cancellationToken: ct);
        Assert.True(noVfoxResult.TryGetSuccess(out var noVfoxReport));
        Assert.NotEmpty(noVfoxReport.Conflicts);
        Assert.NotNull(noVfoxReport.VfoxUnavailableReason);
    }

    [Fact]
    public async Task SupportBundleExporterRedactsSecretsExcludesPrivateDetailsCapsLogsAndNeedsNoLocks()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopCurrent = Path.Combine(scoopRoot, "apps", "scoop", "current");
        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var xdgConfigDir = Path.Combine(sandbox.UserProfileDirectory, ".config");
        Directory.CreateDirectory(scoopCurrent);
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(Path.Combine(xdgConfigDir, "scoop"));
        Directory.CreateDirectory(pathProvider.LogsDirectory);
        Directory.CreateDirectory(pathProvider.DataRoot);

        // Seed sensitive configs with proxy credentials, Bearer/PAT tokens, and %USERPROFILE% paths.
        var settingsJson = $$"""
            {
              "schemaVersion": 1,
              "hasCompletedOnboarding": true,
              "theme": "dark",
              "language": "en-US",
              "enableClassicContextMenu": false,
              "dismissedCheckupRuleIds": [],
              "customScoopRoot": "{{scoopRoot.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "customVfoxHome": "{{vfoxHome.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            }
            """;
        await File.WriteAllTextAsync(pathProvider.SettingsFilePath, settingsJson, Utf8NoBom, ct);

        var scoopConfigJson = """
            {
              "proxy": "http://alice:supersecretpass@127.0.0.1:7890",
              "aria2-enabled": true
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(xdgConfigDir, "scoop", "config.json"), scoopConfigJson, Utf8NoBom, ct);

        var vfoxConfigYaml = $"""
            storage:
              sdkPath: {sandbox.UserProfileDirectory.Replace('\\', '/')}/custom-sdks
            proxy:
              enable: true
              url: https://tokensecret@proxy.internal:8443
            """;
        var dotVfoxDir = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(dotVfoxDir);
        await File.WriteAllTextAsync(Path.Combine(dotVfoxDir, "config.yaml"), vfoxConfigYaml, Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(vfoxHome, "config.yaml"), vfoxConfigYaml, Utf8NoBom, ct);

        // Seed private shortcut entry + raw audit entries that MUST NOT leak in full detail into the ZIP.
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var shortcutService = new ShortcutCatalogService(
            pathProvider,
            lockManager,
            new NativeShortcutFileService(),
            new AliasCollisionDetector(pathProvider),
            AtomicFileWriter.Default,
            timeProvider: sandbox.TimeProvider);

        var privateExePath = Path.Combine(sandbox.UserProfileDirectory, "top-secret-folder", "my-private-tool.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(privateExePath)!);
        await File.WriteAllTextAsync(privateExePath, "stub", Utf8NoBom, ct);
        var addShortcut = await shortcutService.AddAsync(
            new ShortcutUpsertRequest("privtool", ShortcutTargetKind.Executable, privateExePath, ShortcutOwner.UserCustom),
            ct);
        Assert.True(addShortcut.IsSuccess);

        using var auditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var writeAudit = await auditWriter.WriteAsync(
            new AuditLogEntry(
                sandbox.TimeProvider.GetUtcNow(),
                ProcessRole.Gui,
                "secret.operation",
                "PRIVATE_AUDIT_TARGET_MARKER",
                AuditOutcome.Success,
                WinRackErrorCode.None,
                "PRIVATE_AUDIT_DETAIL_MARKER"),
            ct);
        Assert.True(writeAudit.IsSuccess);
        await auditWriter.WriteAsync(
            new AuditLogEntry(
                sandbox.TimeProvider.GetUtcNow().AddMinutes(1),
                ProcessRole.Gui,
                "secret.operation",
                "PRIVATE_AUDIT_REJECTED",
                AuditOutcome.Rejected,
                WinRackErrorCode.RequiresInteractiveGui,
                "PRIVATE_REJECTED_DETAIL"),
            ct);
        await auditWriter.WriteAsync(
            new AuditLogEntry(
                sandbox.TimeProvider.GetUtcNow().AddMinutes(2),
                ProcessRole.Gui,
                "secret.operation",
                "PRIVATE_AUDIT_FAILED",
                AuditOutcome.Failed,
                WinRackErrorCode.GeneralError,
                "PRIVATE_FAILED_DETAIL"),
            ct);

        using var cliAuditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        using var uacAuditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Uac, sandbox.TimeProvider);
        await cliAuditWriter.WriteAsync(
            new AuditLogEntry(sandbox.TimeProvider.GetUtcNow().AddMinutes(3), ProcessRole.Cli, "cli.op", "cli.target", AuditOutcome.Success, WinRackErrorCode.None),
            ct);
        await uacAuditWriter.WriteAsync(
            new AuditLogEntry(sandbox.TimeProvider.GetUtcNow().AddMinutes(4), ProcessRole.Uac, "uac.op", "uac.target", AuditOutcome.Success, WinRackErrorCode.None),
            ct);

        // Seed logs across 4 days: Dec 8 (today, plus -001), Dec 6 (within 3 days), Dec 4 (expired -> excluded).
        var logTodayBase = Path.Combine(pathProvider.LogsDirectory, "winrack-gui-20261208.log");
        var logTodaySeq1 = Path.Combine(pathProvider.LogsDirectory, "winrack-cli-20261208-001.log");
        var logTwoDaysAgo = Path.Combine(pathProvider.LogsDirectory, "winrack-uac-20261206.log");
        var logExpired = Path.Combine(pathProvider.LogsDirectory, "winrack-gui-20261204.log");

        await File.WriteAllTextAsync(logTodaySeq1, $"Auth: Bearer abc123secrettoken PATH={sandbox.UserProfileDirectory}\\bin\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(logTodayBase, "Proxy=http://bob:pw1234@proxy.local:8080\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(logTwoDaysAgo, "github_pat_12345678901234567890abcde\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(logExpired, "EXPIRED_DAY4_SHOULD_NOT_BE_INCLUDED\n", Utf8NoBom, ct);

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = sandbox.UserProfileDirectory,
            ["XDG_CONFIG_HOME"] = xdgConfigDir,
            ["SCOOP"] = scoopRoot,
            ["VFOX_HOME"] = vfoxHome,
            ["SUPER_PRIVATE_ENV_KEY"] = "SHOULD_NOT_APPEAR_IN_BUNDLE",
        };

        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, timeProvider: sandbox.TimeProvider);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var vfoxResolver = new VfoxPathResolver(
            new FakeProcessRunner(),
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var analyzer = new PathConflictAnalyzer(pathProvider, scoopResolver, vfoxResolver, freshProvider, null, settingsStore, sandbox.TimeProvider, () => envVars);

        var exporter = new SupportBundleExporter(
            pathProvider,
            scoopResolver,
            vfoxResolver,
            checkupEngine,
            analyzer,
            shortcutService,
            auditWriter,
            settingsStore,
            scoopScanner,
            sandbox.TimeProvider,
            sandbox.UserProfileDirectory);

        // Hold ALL 4 cross-process domain locks AND hold an open write share on today's log to prove export is lock-free & shared-read.
        var allLocks = await lockManager.AcquireManyAsync(
            [LockDomain.Settings, LockDomain.Scoop, LockDomain.Vfox, LockDomain.Launcher],
            "test.hold-all-locks",
            cancellationToken: ct);
        Assert.True(allLocks.TryGetSuccess(out var allLease));

        var zipPath = Path.Combine(sandbox.RootDirectory, "exports", "winrack-support.zip");
        await using (allLease)
        using (new FileStream(logTodayBase, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var invalidUnc = await exporter.ExportAsync(@"\\server\share\bundle.zip", cancellationToken: ct);
            Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(invalidUnc));

            var invalidExt = await exporter.ExportAsync(Path.Combine(sandbox.RootDirectory, "bundle.txt"), cancellationToken: ct);
            Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(invalidExt));

            var exportResult = await exporter.ExportAsync(zipPath, cancellationToken: ct);
            Assert.True(exportResult.TryGetSuccess(out var result));
            Assert.True(File.Exists(result.OutputZipPath));
            Assert.Equal(4, result.IncludedConfigCount);
            Assert.Equal(3, result.IncludedLogFileCount);
            Assert.Equal(0, result.SkippedLogFileCount);
            Assert.Equal(5, result.AuditTotalCount);

            await using var archive = await ZipFile.OpenReadAsync(zipPath, ct);
            var entryNames = archive.Entries.Select(static e => e.FullName).ToArray();
            Assert.Contains("environment.json", entryNames);
            Assert.Contains("doctor.json", entryNames);
            Assert.Contains("configs/settings.json", entryNames);
            Assert.Contains("configs/scoop-config.json", entryNames);
            Assert.Contains("configs/vfox-config.yaml", entryNames);
            Assert.Contains("configs/vfox-shared-config.yaml", entryNames);
            Assert.DoesNotContain("configs/shortcuts.json", entryNames);
            Assert.DoesNotContain(entryNames, static name => name.StartsWith("audit/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("logs/winrack-gui-20261204.log", entryNames);

            var allContent = new StringBuilder();
            foreach (var entry in archive.Entries)
            {
                await using var entryStream = await entry.OpenAsync(ct);
                using var reader = new StreamReader(entryStream, Utf8NoBom);
                allContent.AppendLine(await reader.ReadToEndAsync(ct));
            }

            var combinedText = allContent.ToString();
            Assert.DoesNotContain("supersecretpass", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("tokensecret", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("abc123secrettoken", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("pw1234", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("github_pat_12345678901234567890abcde", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain(sandbox.UserProfileDirectory, combinedText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sandbox.UserProfileDirectory.Replace('\\', '/'), combinedText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<USERPROFILE>", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("SHOULD_NOT_APPEAR_IN_BUNDLE", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("my-private-tool.exe", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE_AUDIT_TARGET_MARKER", combinedText, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE_AUDIT_DETAIL_MARKER", combinedText, StringComparison.Ordinal);

            // Verify shortcut health counts exist in doctor.json while private paths stay excluded.
            var doctorEntry = archive.GetEntry("doctor.json")!;
            await using var docStream = await doctorEntry.OpenAsync(ct);
            using var docJson = await JsonDocument.ParseAsync(docStream, cancellationToken: ct);
            Assert.Equal(1, docJson.RootElement.GetProperty("shortcutHealth").GetProperty("totalCount").GetInt32());
        }

        // Verify strict byte budget truncation keeps newest logs first within MaxRawLogBytes.
        var bigLog = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            bigLog.Append(CultureInfo.InvariantCulture, $"line-{i:D4}: sample diagnostic payload\n");
        }

        await File.WriteAllTextAsync(logTodaySeq1, bigLog.ToString(), Utf8NoBom, ct);
        var cappedZipPath = Path.Combine(sandbox.RootDirectory, "exports", "capped.zip");
        var cappedExport = await exporter.ExportAsync(
            cappedZipPath,
            new SupportBundleExportOptions(LogWindowDays: 3, MaxRawLogBytes: 1024),
            ct);
        Assert.True(cappedExport.TryGetSuccess(out var cappedResult));
        Assert.True(cappedResult.LogsTruncated);
        Assert.True(cappedResult.TotalRawLogBytes <= 1024);
        Assert.True(cappedResult.SkippedLogFileCount >= 1);
    }

    [Fact]
    public async Task SupportBundleExporterStripsDpapiProtectedUrlBase64FromSettingsJson()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        pathProvider.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var auditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var shortcutService = new ShortcutCatalogService(
            pathProvider,
            lockManager,
            new NativeShortcutFileService(),
            new AliasCollisionDetector(pathProvider),
            AtomicFileWriter.Default,
            auditWriter,
            sandbox.TimeProvider);

        var protectedBlob = Win32DataProtectionInterop.ProtectUtf8ToBase64("http://alice:SecretProxyPass42@127.0.0.1:7890");
        var saveResult = await settingsStore.SaveAsync(
            WinRackSettings.CreateDefault() with
            {
                DismissedCheckupRuleIds = ["baseline.aria2"],
                UnifiedProxy = new UnifiedProxySettingsRecord(
                    WinRackProxyMode.Custom,
                    protectedBlob,
                    "http://***:***@127.0.0.1:7890"),
            },
            recordSnapshot: false,
            cancellationToken: ct);
        Assert.True(saveResult.IsSuccess);

        var xdgConfigDir = Path.Combine(sandbox.UserProfileDirectory, ".config");
        var scoopConfigDir = Path.Combine(xdgConfigDir, "scoop");
        Directory.CreateDirectory(scoopConfigDir);
        // Seed malformed JSON to confirm TrySanitizeJsonConfig skips invalid JSON without failing export.
        await File.WriteAllTextAsync(Path.Combine(scoopConfigDir, "config.json"), "{ invalid json", Utf8NoBom, ct);

        // Seed a PATH shadowing conflict between a user directory and Scoop shims so conflict sanitization is exercised.
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopShims = Path.Combine(scoopRoot, "shims");
        var dirA = Path.Combine(sandbox.RootDirectory, "path-a");
        Directory.CreateDirectory(Path.Combine(scoopRoot, "apps", "scoop", "current"));
        Directory.CreateDirectory(scoopShims);
        Directory.CreateDirectory(dirA);
        await File.WriteAllTextAsync(Path.Combine(dirA, "node.exe"), "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(scoopShims, "node.exe"), "stub", Utf8NoBom, ct);

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = $"{dirA};{scoopShims}",
            ["SCOOP"] = scoopRoot,
            ["XDG_CONFIG_HOME"] = xdgConfigDir,
        };
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, timeProvider: sandbox.TimeProvider);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var vfoxResolver = new VfoxPathResolver(
            new FakeProcessRunner(),
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var analyzer = new PathConflictAnalyzer(pathProvider, scoopResolver, vfoxResolver, freshProvider, null, settingsStore, sandbox.TimeProvider, () => envVars);

        var exporter = new SupportBundleExporter(
            pathProvider,
            scoopResolver,
            vfoxResolver,
            checkupEngine,
            analyzer,
            shortcutService,
            auditWriter,
            settingsStore,
            scoopScanner,
            sandbox.TimeProvider,
            sandbox.UserProfileDirectory);

        var zipPath = Path.Combine(sandbox.RootDirectory, "exports", "dpapi-stripped.zip");
        var exportRes = await exporter.ExportAsync(zipPath, cancellationToken: ct);
        Assert.True(exportRes.TryGetSuccess(out _));

        await using var archive = await ZipFile.OpenReadAsync(zipPath, ct);
        var settingsEntry = archive.GetEntry("configs/settings.json");
        Assert.NotNull(settingsEntry);
        await using var stream = await settingsEntry.OpenAsync(ct);
        using var reader = new StreamReader(stream, Utf8NoBom);
        var exportedSettings = await reader.ReadToEndAsync(ct);

        Assert.Contains("\"mode\": \"custom\"", exportedSettings, StringComparison.Ordinal);
        Assert.Contains("\"redactedDisplayUrl\": \"http://***:***@127.0.0.1:7890\"", exportedSettings, StringComparison.Ordinal);
        Assert.DoesNotContain("protectedUrlBase64", exportedSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(protectedBlob, exportedSettings, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretProxyPass42", exportedSettings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BootstrapOrchestratorRunsFourStepsRetriesTimeoutAndDegradesGracefullyOnUacAndOldVfox()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var shimDir = Path.Combine(scoopRoot, "shims");
        var vfoxExe = Path.Combine(shimDir, "vfox.cmd");

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
        };

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        await settingsStore.SaveAsync(
            WinRackSettings.CreateDefault() with { WindowPlacement = new WindowPlacementRecord(12, 24, 1280, 800, false) },
            recordSnapshot: false,
            cancellationToken: ct);

        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);

        var vfoxVersion = "vfox version 1.0.8";
        var scoopBootstrapAttempts = 0;
        var runner = new FakeProcessRunner
        {
            Handler = request =>
            {
                if (request.Arguments.Contains("get.scoop.sh") ||
                    (request.Arguments.Count > 0 && request.Arguments[^1].Contains("get.scoop.sh", StringComparison.Ordinal)))
                {
                    scoopBootstrapAttempts++;
                    // Assert proxy credentials NEVER appear in CLI arguments and ARE isolated inside env vars.
                    Assert.DoesNotContain(request.Arguments, static arg => arg.Contains("proxypass", StringComparison.OrdinalIgnoreCase));
                    Assert.NotNull(request.AdditionalEnvironmentVariables);
                    Assert.Equal("http://proxyuser:proxypass@proxy.local:8888", request.AdditionalEnvironmentVariables!["HTTPS_PROXY"]);

                    if (scoopBootstrapAttempts == 1)
                    {
                        return ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(
                            WinRackErrorCode.ProcessTimeout,
                            "Simulated 30s timeout."));
                    }

                    var scoopBinDir = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
                    Directory.CreateDirectory(scoopBinDir);
                    File.WriteAllText(Path.Combine(scoopBinDir, "scoop.ps1"), "# mock scoop\n", Utf8NoBom);
                    Directory.CreateDirectory(shimDir);
                    File.WriteAllText(Path.Combine(shimDir, "git.exe"), "stub", Utf8NoBom);
                    File.WriteAllText(vfoxExe, $"@echo off\necho {vfoxVersion}\n", Utf8NoBom);
                    return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, "Scoop installed", string.Empty, TimeSpan.FromMilliseconds(50))));
                }

                if (request.FilePath.EndsWith("vfox.cmd", StringComparison.OrdinalIgnoreCase))
                {
                    return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, vfoxVersion, string.Empty, TimeSpan.FromMilliseconds(10))));
                }

                return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10))));
            },
        };

        var vfoxResolver = new VfoxPathResolver(
            runner,
            environmentVariableReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: sandbox.RootDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);

        var fakeExecutor = new FakeScoopExecutor();
        var longPathRule = new BaselineLongPathsRule(new DenyingElevationHelper(), longPathsReader: () => 0);
        var devModeRule = new BaselineDeveloperModeRule(new DenyingElevationHelper(), developerModeReader: () => 0, policyOverrideReader: () => null);
        var aria2Rule = new BaselineAria2Rule(fakeExecutor, scoopConfigStore);
        var checkupEngine = new CheckupEngine(
            [longPathRule, devModeRule, aria2Rule],
            scoopResolver,
            scoopScanner,
            scoopConfigStore,
            settingsStore,
            pathProvider,
            fakeExecutor,
            sandbox.TimeProvider);

        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            fakeExecutor,
            checkupEngine,
            vfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            scoopInstallAttemptTimeout: TimeSpan.FromSeconds(5),
            maxScoopInstallAttempts: 3,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                ScoopScriptDownloader: async (dest, _, token) =>
                {
                    await File.WriteAllTextAsync(dest, "# mock get.scoop.sh\n", Utf8NoBom, token);
                    return WinRackResult.Ok();
                },
                TempDirectoryOverride: Path.Combine(sandbox.RootDirectory, "bootstrap-temp")));

        var progressMessages = new List<BootstrapStepProgress>();
        var result = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                TransientProxyUrl = "http://proxyuser:proxypass@proxy.local:8888",
                SelectedBaselineRuleIds = [BaselineAria2Rule.CanonicalRuleId, BaselineLongPathsRule.CanonicalRuleId],
                OnProgress = p => progressMessages.Add(p),
            },
            ct);

        Assert.True(result.TryGetSuccess(out var report));
        Assert.True(report.Succeeded);
        Assert.True(report.CompletedWithDegradations);
        Assert.True(report.ScoopReady);
        Assert.False(report.VfoxReady);
        Assert.True(report.VfoxDegraded);
        Assert.True(report.UacDenied);
        Assert.Equal(2, scoopBootstrapAttempts);
        Assert.Contains(report.Warnings, static w => w.ErrorCode == WinRackErrorCode.ElevationDenied);
        Assert.Contains(report.Warnings, static w => w.ErrorCode == WinRackErrorCode.VfoxVersionTooOld);
        Assert.DoesNotContain(progressMessages, static p => p.Message.Contains("proxypass", StringComparison.OrdinalIgnoreCase));
        Assert.Single(fakeExecutor.ExecutedCommands, static args => args.SequenceEqual(["install", "main/aria2"]));

        // Verify HasCompletedOnboarding was set cleanly while preserving WindowPlacement.
        var reloaded = await settingsStore.LoadAsync(ct);
        Assert.True(reloaded.TryGetSuccess(out var loadedSettings));
        Assert.True(loadedSettings.Settings.HasCompletedOnboarding);
        Assert.NotNull(loadedSettings.Settings.WindowPlacement);
        Assert.Equal(1280, loadedSettings.Settings.WindowPlacement.Width);

        // Invalid proxy URL returns ValidationFailed cleanly before executing any steps.
        var badProxy = await orchestrator.ExecuteAsync(new BootstrapOptions { TransientProxyUrl = "not a valid proxy" }, ct);
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(badProxy));
    }

    [Fact]
    public async Task BootstrapOrchestratorSurfacesVersionFoxFallbackWhenVfoxMissingAndStopsWhenScoopFails()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["SCOOP"] = scoopRoot };

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);

        var runner = new FakeProcessRunner
        {
            Handler = _ => ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(
                WinRackErrorCode.ProcessTimeout,
                "Timed out.")),
        };
        var vfoxResolver = new VfoxPathResolver(
            runner,
            environmentVariableReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: sandbox.RootDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);
        var failingExecutor = new FakeScoopExecutor { NextExitCode = 1 };
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, failingExecutor, sandbox.TimeProvider);

        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            failingExecutor,
            checkupEngine,
            vfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            maxScoopInstallAttempts: 2,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                ScoopScriptDownloader: async (dest, _, token) =>
                {
                    await File.WriteAllTextAsync(dest, "# mock get.scoop.sh\n", Utf8NoBom, token);
                    return WinRackResult.Ok();
                },
                TempDirectoryOverride: Path.Combine(sandbox.RootDirectory, "bootstrap-temp")));

        // When Scoop install fails after retries, report Succeeded=false with ProcessTimeout and onboarding NOT marked complete.
        var failResult = await orchestrator.ExecuteAsync(cancellationToken: ct);
        Assert.True(failResult.TryGetSuccess(out var failReport));
        Assert.False(failReport.Succeeded);
        Assert.Equal(BootstrapStepStatus.Failed, failReport.Steps[^1].Status);
        Assert.Equal(WinRackErrorCode.ProcessTimeout, failReport.Steps[^1].ErrorCode);

        var settingsAfterFail = await settingsStore.LoadAsync(ct);
        Assert.True(settingsAfterFail.TryGetSuccess(out var loadedFailSettings));
        Assert.False(loadedFailSettings.Settings.HasCompletedOnboarding);

        // Now create Scoop root + scoop.ps1 + git.exe, keep vfox absent, verify fallback hint to versionfox bucket when main/vfox fails.
        var fallbackScoopBin = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        var fallbackShimsDir = Path.Combine(scoopRoot, "shims");
        Directory.CreateDirectory(fallbackScoopBin);
        Directory.CreateDirectory(fallbackShimsDir);
        await File.WriteAllTextAsync(Path.Combine(fallbackScoopBin, "scoop.ps1"), "# mock scoop\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(fallbackShimsDir, "git.exe"), "stub", Utf8NoBom, ct);
        var fallbackResult = await orchestrator.ExecuteAsync(
            new BootstrapOptions { EnableLongPaths = false, EnableDeveloperMode = false, MarkOnboardingCompleted = false },
            ct);
        Assert.True(fallbackResult.TryGetSuccess(out var fallbackReport));
        Assert.True(fallbackReport.Succeeded);
        Assert.True(fallbackReport.ScoopReady);
        Assert.False(fallbackReport.VfoxReady);
        Assert.True(fallbackReport.VfoxDegraded);
        var vfoxWarning = Assert.Single(fallbackReport.Warnings, static w => w.ErrorCode == WinRackErrorCode.VfoxNotFound);
        Assert.Contains("version-fox/scoop-bucket.git", vfoxWarning.RemediationHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FreshEnvironmentLauncherLaunchesExecutableWithFreshEnvAndDelegatesDirectoryUrlToShell()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        using var auditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        var catalogService = new ShortcutCatalogService(
            pathProvider,
            lockManager,
            new NativeShortcutFileService(),
            new AliasCollisionDetector(pathProvider),
            AtomicFileWriter.Default,
            auditWriter,
            sandbox.TimeProvider);

        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var probeScript = Path.Combine(sandbox.RootDirectory, "dump-env.cmd");
        var envDumpOutput = Path.Combine(sandbox.RootDirectory, "child-env.txt");
        await File.WriteAllTextAsync(
            probeScript,
            "@echo off\r\n(\r\n  echo WINRACK_TEST_FRESH=%WINRACK_TEST_FRESH%\r\n  echo WINRACK_STALE_VAR=%WINRACK_STALE_VAR%\r\n) > \"%~1\"\r\n",
            Utf8NoBom,
            ct);

        var targetDir = Path.Combine(sandbox.RootDirectory, "projects");
        Directory.CreateDirectory(targetDir);

        var addedExe = await catalogService.AddAsync(
            new ShortcutUpsertRequest(
                "envprobe",
                ShortcutTargetKind.Executable,
                cmdExe,
                ShortcutOwner.UserCustom,
                Arguments: $"/d /c \"\"{probeScript}\" \"{envDumpOutput}\"\"",
                WorkingDirectory: targetDir),
            ct);
        var addedDir = await catalogService.AddAsync(
            new ShortcutUpsertRequest("projdir", ShortcutTargetKind.Directory, targetDir, ShortcutOwner.UserCustom),
            ct);
        var addedUrl = await catalogService.AddAsync(
            new ShortcutUpsertRequest("docsurl", ShortcutTargetKind.Url, "https://winrack.chonkybird.com", ShortcutOwner.UserCustom),
            ct);

        Assert.True(addedExe.TryGetSuccess(out var addedExeEntry));
        Assert.True(addedDir.TryGetSuccess(out var addedDirEntry));
        Assert.True(addedUrl.TryGetSuccess(out var addedUrlEntry));

        // Pollute parent environment briefly and ensure fresh Registry block does NOT inherit stale parent env.
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var freshMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = systemRoot,
            ["WINDIR"] = systemRoot,
            ["COMSPEC"] = cmdExe,
            ["PATH"] = Path.GetDirectoryName(cmdExe)!,
            ["WINRACK_TEST_FRESH"] = "CLEAN_VALUE_123",
        };
        var freshProvider = new Win32FreshEnvironmentProvider(
            () => freshMap,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WINRACK_STALE_VAR"] = "SHOULD_BE_STRIPPED",
            });

        var capturedShellStarts = new List<ProcessStartInfo>();
        var launcher = new FreshEnvironmentLauncher(
            catalogService,
            freshProvider,
            auditWriter,
            sandbox.TimeProvider,
            ProcessRole.Cli,
            shellStarter: psi =>
            {
                capturedShellStarts.Add(psi);
                return WinRackResult.Ok<int?>(4242);
            });

        Environment.SetEnvironmentVariable("WINRACK_STALE_VAR", "SHOULD_BE_STRIPPED");
        try
        {
            var exeLaunch = await launcher.LaunchByAliasIdAsync(addedExeEntry.AliasId, ct);
            Assert.True(exeLaunch.TryGetSuccess(out var launchedExe));
            Assert.True(launchedExe.UsedFreshEnvironment);

            if (launchedExe.ProcessId is int launchedPid)
            {
                try
                {
                    using var childProcess = Process.GetProcessById(launchedPid);
                    await childProcess.WaitForExitAsync(ct);
                }
                catch (ArgumentException)
                {
                    // Child already exited before lookup.
                }
                catch (InvalidOperationException)
                {
                    // Child process handle already closed.
                }
            }

            await WaitForFileContentAsync(envDumpOutput, ct);
            var childEnvText = await File.ReadAllTextAsync(envDumpOutput, Utf8NoBom, ct);
            Assert.Contains("WINRACK_TEST_FRESH=CLEAN_VALUE_123", childEnvText, StringComparison.Ordinal);
            Assert.DoesNotContain("SHOULD_BE_STRIPPED", childEnvText, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINRACK_STALE_VAR", null);
        }

        // Directory and URL shortcuts use ShellExecuteExW (UseShellExecute=true) and declare UsedFreshEnvironment=false.
        var dirLaunch = await launcher.LaunchByAliasIdAsync(addedDirEntry.AliasId, ct);
        Assert.True(dirLaunch.TryGetSuccess(out var launchedDir));
        Assert.False(launchedDir.UsedFreshEnvironment);
        Assert.NotNull(launchedDir.Note);

        var urlLaunch = await launcher.LaunchByAliasIdAsync(addedUrlEntry.AliasId, ct);
        Assert.True(urlLaunch.TryGetSuccess(out var launchedUrl));
        Assert.False(launchedUrl.UsedFreshEnvironment);
        Assert.Equal(2, capturedShellStarts.Count);
        Assert.All(capturedShellStarts, static psi =>
        {
            Assert.True(psi.UseShellExecute);
            Assert.Equal("open", psi.Verb);
        });

        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(await launcher.LaunchByAliasIdAsync("  ", ct)));
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await launcher.LaunchByAliasIdAsync("missing-id", ct)));

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        Assert.Equal(WinRackErrorCode.Cancelled, GetFailureCode(await launcher.LaunchByAliasIdAsync(addedDirEntry.AliasId, cancelledCts.Token)));

        // Exercise validation failures (missing executable, invalid working directory, missing directory, failing shell starter, unsupported URL scheme).
        var tempExe = Path.Combine(sandbox.RootDirectory, "ephemeral.exe");
        var badWorkDir = Path.Combine(sandbox.RootDirectory, "ephemeral-workdir");
        Directory.CreateDirectory(badWorkDir);
        await File.WriteAllTextAsync(tempExe, "stub", Utf8NoBom, ct);
        var ephemeralEntry = (await catalogService.AddAsync(
            new ShortcutUpsertRequest("ephem", ShortcutTargetKind.Executable, tempExe, ShortcutOwner.UserCustom, WorkingDirectory: badWorkDir),
            ct));
        Assert.True(ephemeralEntry.TryGetSuccess(out var ephem));

        Directory.Delete(badWorkDir);
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await launcher.LaunchByAliasIdAsync(ephem.AliasId, ct)));

        File.Delete(tempExe);
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await launcher.LaunchByAliasIdAsync(ephem.AliasId, ct)));

        var failingShellLauncher = new FreshEnvironmentLauncher(
            catalogService,
            freshProvider,
            auditWriter,
            sandbox.TimeProvider,
            ProcessRole.Cli,
            executableStarter: _ => WinRackResult.Fail<int?>(WinRackErrorCode.GeneralError, "exec failed"),
            shellStarter: _ => WinRackResult.Fail<int?>(WinRackErrorCode.GeneralError, "shell failed"));
        Assert.Equal(WinRackErrorCode.GeneralError, GetFailureCode(await failingShellLauncher.LaunchByAliasIdAsync(addedUrlEntry.AliasId, ct)));
        Assert.Equal(WinRackErrorCode.GeneralError, GetFailureCode(await failingShellLauncher.LaunchByAliasIdAsync(addedExeEntry.AliasId, ct)));

        Directory.Delete(targetDir);
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await launcher.LaunchByAliasIdAsync(addedDirEntry.AliasId, ct)));

        // Write a non-HTTP(S) URL shortcut directly into shortcuts.json to assert UnsupportedShortcutTarget guard.
        var maliciousShortcutsJson = """
            {
              "schemaVersion": 1,
              "items": [
                {
                  "aliasId": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "alias": "badurl",
                  "owner": "UserCustom",
                  "scoopScope": null,
                  "scoopAppName": null,
                  "kind": "Url",
                  "targetPath": "file:///C:/Windows/System32/calc.exe",
                  "arguments": null,
                  "workingDirectory": null,
                  "iconPath": null,
                  "createdAtUtc": "2026-12-08T12:00:00Z"
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(pathProvider.ShortcutsFilePath, maliciousShortcutsJson, Utf8NoBom, ct);
        Assert.Equal(WinRackErrorCode.UnsupportedShortcutTarget, GetFailureCode(await launcher.LaunchByAliasIdAsync("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", ct)));

        // Newer schemaVersion in shortcuts.json stops launch cleanly without mutating disk state.
        await File.WriteAllTextAsync(pathProvider.ShortcutsFilePath, "{\"schemaVersion\":999,\"items\":[]}\n", Utf8NoBom, ct);
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, GetFailureCode(await launcher.LaunchByAliasIdAsync(addedDirEntry.AliasId, ct)));
    }

    [Fact]
    public async Task BootstrapOrchestratorUpgradesScoopManagedVfoxAndPopulatedSupportBundleCoversItems()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopAppBin = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        var scoopShims = Path.Combine(scoopRoot, "shims");
        var vfoxAppCurrent = Path.Combine(scoopRoot, "apps", "vfox", "current");
        var vfoxExe = Path.Combine(vfoxAppCurrent, "vfox.cmd");
        Directory.CreateDirectory(scoopAppBin);
        Directory.CreateDirectory(scoopShims);
        Directory.CreateDirectory(vfoxAppCurrent);
        await File.WriteAllTextAsync(Path.Combine(scoopAppBin, "scoop.ps1"), "# mock scoop\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(scoopShims, "git.exe"), "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(vfoxExe, "@echo off\r\necho vfox version 1.0.9\r\n", Utf8NoBom, ct);

        CreateScoopBucketWithGitOrigin(scoopRoot, "main", "https://github.com/ScoopInstaller/Main.git", ["ripgrep"]);
        var rgAppCurrent = Path.Combine(scoopRoot, "apps", "ripgrep", "current");
        Directory.CreateDirectory(rgAppCurrent);
        await File.WriteAllTextAsync(Path.Combine(rgAppCurrent, "manifest.json"), "{\"version\":\"14.1.0\"}\n", Utf8NoBom, ct);

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
            ["PATH"] = $"{vfoxAppCurrent};{scoopShims}",
        };
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var freshProvider = new Win32FreshEnvironmentProvider(
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = envVars["PATH"]! },
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var realVfoxRunner = new CliWrapProcessRunner(freshProvider, sandbox.TimeProvider);
        var vfoxResolver = new VfoxPathResolver(
            realVfoxRunner,
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "vfox.cmd",
            useFreshEnvironment: false);

        var executor = new FakeScoopExecutor();
        var vfoxUpgradeCount = 0;
        var upgradingExecutor = new CallbackScoopExecutor(args =>
        {
            executor.ExecutedCommands.Add(args);
            if (args.SequenceEqual(["update", "vfox"]))
            {
                vfoxUpgradeCount++;
                File.WriteAllText(vfoxExe, "@echo off\r\necho vfox version 1.1.0\r\n", Utf8NoBom);
            }
        });

        var checkupEngine = new CheckupEngine(
            [new CoreToolsRule()],
            scoopResolver,
            scoopScanner,
            scoopConfigStore,
            settingsStore,
            pathProvider,
            upgradingExecutor,
            sandbox.TimeProvider);

        var runner = new FakeProcessRunner();
        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            upgradingExecutor,
            checkupEngine,
            vfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => null,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null);

        var upgradeRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallScoopIfMissing = false,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                UpgradeOutdatedVfox = true,
                SelectedBaselineRuleIds = [],
            },
            ct);
        Assert.True(upgradeRun.TryGetSuccess(out var upgradeReport));
        Assert.True(upgradeReport.Succeeded);
        Assert.True(upgradeReport.VfoxReady);
        Assert.False(upgradeReport.VfoxDegraded);
        Assert.Equal(1, vfoxUpgradeCount);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Assert.Equal(WinRackErrorCode.Cancelled, GetFailureCode(await orchestrator.ExecuteAsync(cancellationToken: cancelled.Token)));

        // Export support bundle with corrupt settings.json while checkup, buckets, apps, and conflicts exist.
        await File.WriteAllTextAsync(pathProvider.SettingsFilePath, "{ corrupt-json", Utf8NoBom, ct);
        var fakeVfox = new FakeVfoxService
        {
            NextDoctorReport = new VfoxDoctorReport(
                false,
                [new VfoxDoctorIssue("sdk.drift", VfoxDoctorSeverity.Warning, "drift", SdkName: "flutter", IsSdkDrift: true)],
                "{}",
                true),
        };
        var analyzer = new PathConflictAnalyzer(pathProvider, scoopResolver, vfoxResolver, freshProvider, fakeVfox, settingsStore, sandbox.TimeProvider, () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = envVars["PATH"]! });
        var catalogService = new ShortcutCatalogService(pathProvider, lockManager, new NativeShortcutFileService(), new AliasCollisionDetector(pathProvider), AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);
        var exporter = new SupportBundleExporter(pathProvider, scoopResolver, vfoxResolver, checkupEngine, analyzer, catalogService, null, settingsStore, scoopScanner, sandbox.TimeProvider, sandbox.UserProfileDirectory);

        var zipPath = Path.Combine(sandbox.RootDirectory, "populated.zip");
        var populatedExport = await exporter.ExportAsync(zipPath, cancellationToken: ct);
        Assert.True(populatedExport.TryGetSuccess(out var popResult));
        Assert.True(File.Exists(popResult.OutputZipPath));

        // Both SupportBundleExporter and PathConflictAnalyzer MUST leave corrupt settings.json untouched with zero backup files.
        Assert.Equal("{ corrupt-json", await File.ReadAllTextAsync(pathProvider.SettingsFilePath, Utf8NoBom, ct));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(pathProvider.SettingsFilePath)!, "*.bak*", SearchOption.TopDirectoryOnly));
        Assert.True((await analyzer.AnalyzeAsync(cancellationToken: ct)).IsSuccess);
        Assert.Equal("{ corrupt-json", await File.ReadAllTextAsync(pathProvider.SettingsFilePath, Utf8NoBom, ct));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(pathProvider.SettingsFilePath)!, "*.bak*", SearchOption.TopDirectoryOnly));

        await using (var populatedArchive = await ZipFile.OpenReadAsync(zipPath, ct))
        {
            var envEntry = populatedArchive.GetEntry("environment.json")!;
            await using var envStream = await envEntry.OpenAsync(ct);
            using var envJson = await JsonDocument.ParseAsync(envStream, cancellationToken: ct);
            Assert.True(envJson.RootElement.GetProperty("vfox").GetProperty("isVersionSupported").GetBoolean());
        }

        Assert.Equal(WinRackErrorCode.Cancelled, GetFailureCode(await exporter.ExportAsync(zipPath, cancellationToken: cancelled.Token)));
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await exporter.ExportAsync(zipPath, new SupportBundleExportOptions(LogWindowDays: 0), ct)));

        // Extra HeadlessPolicyGuard edge assertions (non-existent package, bulk update flags, bad SDK install, non-local root).
        var guard = new HeadlessPolicyGuard(Path.Combine(scoopRoot, "apps", "winrack", "current", "winrack.exe"));
        var roots = new ScoopRootResolution(scoopRoot, ScoopRootSource.CustomSetting, true, null, false);
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(HeadlessPolicyGuard.EvaluateAppInstall("--bad", null, roots)));
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(HeadlessPolicyGuard.EvaluateAppInstall("nonexistentpkg", null, roots)));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, GetFailureCode(guard.EvaluateAppUpdate(null, ["--all"], roots)));
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(guard.EvaluateAppUpdate("bad arg", null, roots)));
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(HeadlessPolicyGuard.EvaluateAppUninstall("main/pkg", null)));
        Assert.Equal(WinRackErrorCode.InvalidArguments, GetFailureCode(HeadlessPolicyGuard.EvaluateSdkInstall("bad sdk", "1.0.0", officialPlugins: null)));
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(HeadlessPolicyGuard.VerifyOfficialBucketOrigin("main", new ScoopRootResolution(@"\\unc\scoop", ScoopRootSource.None, false, null, false))));

        // Exercise remaining BootstrapOrchestrator branches: missing Scoop+vfox disabled, missing PowerShell, and failing executor.
        var noScoopDir = Path.Combine(sandbox.RootDirectory, "no-scoop");
        var envNoScoop = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["SCOOP"] = noScoopDir };
        var noScoopResolver = new ScoopPathResolver(
            name => envNoScoop.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var failingScoopExec = new FailingResultScoopExecutor();
        var failingVfoxResolver = new VfoxPathResolver(
            runner,
            freshProvider,
            name => envNoScoop.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "missing-vfox.cmd",
            useFreshEnvironment: false);
        var failingCheckup = new CheckupEngine(
            [new BaselineAria2Rule(failingScoopExec, scoopConfigStore)],
            noScoopResolver,
            new ScoopScanner(noScoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider),
            scoopConfigStore,
            settingsStore,
            pathProvider,
            failingScoopExec,
            sandbox.TimeProvider);

        var noPsOrchestrator = new BootstrapOrchestrator(
            noScoopResolver,
            failingScoopExec,
            failingCheckup,
            failingVfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => null,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envNoScoop.TryGetValue(name, out var val) ? val : null);

        var noPsResult = await noPsOrchestrator.ExecuteAsync(new BootstrapOptions { MarkOnboardingCompleted = false }, ct);
        Assert.True(noPsResult.TryGetSuccess(out var noPsReport));
        Assert.False(noPsReport.Succeeded);
        Assert.Equal(WinRackErrorCode.ValidationFailed, noPsReport.Steps[1].ErrorCode);

        var skipScoopResult = await noPsOrchestrator.ExecuteAsync(
            new BootstrapOptions { InstallScoopIfMissing = false, InstallVfoxIfMissing = true, EnableLongPaths = false, EnableDeveloperMode = false, MarkOnboardingCompleted = false },
            ct);
        Assert.True(skipScoopResult.TryGetSuccess(out var skipScoopReport));
        Assert.True(skipScoopReport.Succeeded);
        Assert.True(skipScoopReport.VfoxDegraded);
        Assert.Contains(skipScoopReport.Warnings, static w => w.ErrorCode == WinRackErrorCode.VfoxNotFound);

        var noScoopBin = Path.Combine(noScoopDir, "apps", "scoop", "current", "bin");
        var noScoopShims = Path.Combine(noScoopDir, "shims");
        Directory.CreateDirectory(noScoopBin);
        Directory.CreateDirectory(noScoopShims);
        await File.WriteAllTextAsync(Path.Combine(noScoopBin, "scoop.ps1"), "# mock scoop\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(noScoopShims, "git.exe"), "stub", Utf8NoBom, ct);
        var noVfoxInstall = await noPsOrchestrator.ExecuteAsync(
            new BootstrapOptions { InstallVfoxIfMissing = false, EnableLongPaths = false, EnableDeveloperMode = false, SelectedBaselineRuleIds = [], MarkOnboardingCompleted = false },
            ct);
        Assert.True(noVfoxInstall.TryGetSuccess(out var noVfoxReport));
        Assert.Contains(noVfoxReport.Warnings, static w => w.ErrorCode == WinRackErrorCode.VfoxNotFound);

        var failedVfoxInstall = await noPsOrchestrator.ExecuteAsync(
            new BootstrapOptions { InstallVfoxIfMissing = true, EnableLongPaths = false, EnableDeveloperMode = false, SelectedBaselineRuleIds = [BaselineAria2Rule.CanonicalRuleId], MarkOnboardingCompleted = false },
            ct);
        Assert.True(failedVfoxInstall.TryGetSuccess(out var failedVfoxInstallReport));
        Assert.True(failedVfoxInstallReport.VfoxDegraded);
        Assert.Contains(failedVfoxInstallReport.Warnings, static w => w.Step == BootstrapStepKind.ApplyBaselines);

        // Exercise UAC helper general error degradation (non-1223) and custom invalid vfox home degradation.
        await settingsStore.UpdateCustomVfoxHomeAsync(@"\\unc\bad-vfox-home", cancellationToken: ct);
        var generalErrCheckup = new CheckupEngine(
            [new BaselineLongPathsRule(new FailingElevationHelper(), longPathsReader: () => 0)],
            noScoopResolver,
            new ScoopScanner(noScoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider),
            scoopConfigStore,
            settingsStore,
            pathProvider,
            failingScoopExec,
            sandbox.TimeProvider);
        var generalErrOrchestrator = new BootstrapOrchestrator(
            noScoopResolver,
            failingScoopExec,
            generalErrCheckup,
            failingVfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => null,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envNoScoop.TryGetValue(name, out var val) ? val : null);
        var uacGeneralErrRun = await generalErrOrchestrator.ExecuteAsync(
            new BootstrapOptions { EnableLongPaths = true, EnableDeveloperMode = false, SelectedBaselineRuleIds = [], MarkOnboardingCompleted = false },
            ct);
        Assert.True(uacGeneralErrRun.TryGetSuccess(out var generalErrReport));
        Assert.False(generalErrReport.UacDenied);
        Assert.True(generalErrReport.CompletedWithDegradations);

        // Oversized config (>1 MB) + missing LogsDirectory in SupportBundleExporter.
        var scoopConfigPath = scoopResolver.GetScoopConfigFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(scoopConfigPath)!);
        var bigConfigPayload = new string('x', (1024 * 1024) + 512);
        await File.WriteAllTextAsync(scoopConfigPath, $"{{\"note\":\"{bigConfigPayload}\"}}", Utf8NoBom, ct);
        if (Directory.Exists(pathProvider.LogsDirectory))
        {
            Directory.Delete(pathProvider.LogsDirectory, recursive: true);
        }

        var oversizedZip = Path.Combine(sandbox.RootDirectory, "oversized-cfg.zip");
        var oversizedExport = await exporter.ExportAsync(oversizedZip, cancellationToken: ct);
        Assert.True(oversizedExport.IsSuccess);
        await using (var oversizedArchive = await ZipFile.OpenReadAsync(oversizedZip, ct))
        {
            Assert.DoesNotContain(oversizedArchive.Entries, static e => e.FullName == "configs/scoop-config.json");
        }
        Assert.Equal(WinRackErrorCode.ValidationFailed, GetFailureCode(await exporter.ExportAsync(oversizedZip, new SupportBundleExportOptions(MaxRawLogBytes: 0), ct)));
    }

    [Fact]
    public void BucketFingerprintResolverParsesGitConfigValuesWithCommentsAndQuotes()
    {
        Assert.Equal(
            "https://github.com/ScoopInstaller/Main.git",
            BucketFingerprintResolver.ParseGitConfigValue("https://github.com/ScoopInstaller/Main.git # trailing comment"));
        Assert.Equal(
            "https://github.com/ScoopInstaller/Main.git",
            BucketFingerprintResolver.ParseGitConfigValue("https://github.com/ScoopInstaller/Main.git ; semicolon comment"));
        Assert.Equal(
            "https://github.com/org/repo#1.git",
            BucketFingerprintResolver.ParseGitConfigValue("\"https://github.com/org/repo#1.git\" # comment"));
        Assert.Equal(
            "C:\\path\\with\"quote\n",
            BucketFingerprintResolver.ParseGitConfigValue("\"C:\\\\path\\\\with\\\"quote\\n\" ; tail"));
        Assert.Null(BucketFingerprintResolver.ParseGitConfigValue("\"foo\\qbar\""));
        Assert.Null(BucketFingerprintResolver.ParseGitConfigValue("\"unterminated"));
        Assert.Null(BucketFingerprintResolver.ParseGitConfigValue("  # comment only"));

        // Continuation backslash-newline lines inside .git/config resolve seamlessly through BucketFingerprintResolver.Resolve.
        using var sandbox = new IsolatedWinRackSandbox();
        var bucketDir = Path.Combine(sandbox.RootDirectory, "buckets", "main");
        var gitDir = Path.Combine(bucketDir, ".git");
        var manifestDir = Path.Combine(bucketDir, "bucket");
        Directory.CreateDirectory(gitDir);
        Directory.CreateDirectory(manifestDir);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "0123456789abcdef0123456789abcdef01234567\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(manifestDir, "ripgrep.json"), "{\"version\":\"1.0\"}\n", Utf8NoBom);
        File.WriteAllText(
            Path.Combine(gitDir, "config"),
            "[remote \"origin\"]\n\turl = \"https://github.com/ScoopInstaller/\\\nMain.git\" # split line\n",
            Utf8NoBom);
        var resolved = BucketFingerprintResolver.Resolve(bucketDir);
        Assert.NotNull(resolved);
        Assert.Equal("https://github.com/ScoopInstaller/Main.git", resolved.OriginUrl);
    }

    [Fact]
    public async Task PathConflictAnalyzerIgnoresUnsafeCommandStemsAndSameDirectoryMultipleExtensions()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        var dir1 = Path.Combine(sandbox.RootDirectory, "bin1");
        var dir2 = Path.Combine(sandbox.RootDirectory, "bin2");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);

        await File.WriteAllTextAsync(Path.Combine(dir1, "mytool.exe"), "exe", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(dir1, "mytool.cmd"), "cmd", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(dir1, "safe.exe"), "safe1", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(dir2, "safe.bat"), "safe2", Utf8NoBom, ct);

        var outsideExe = Path.Combine(sandbox.RootDirectory, "outside.exe");
        await File.WriteAllTextAsync(outsideExe, "outside", Utf8NoBom, ct);

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = $"{dir1};{dir2}",
            ["PATHEXT"] = @".\sub\evil;.EXE;.CMD;.BAT",
            ["SCOOP"] = Path.Combine(sandbox.RootDirectory, "scoop"),
            ["VFOX_HOME"] = Path.Combine(sandbox.RootDirectory, "vfox-home"),
        };

        var subDir = Path.Combine(dir1, "sub");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "safe.evil"), "nested-evil", Utf8NoBom, ct);

        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var vfoxResolver = new VfoxPathResolver(
            new FakeProcessRunner(),
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var fakeVfox = new FakeVfoxService
        {
            NextDoctorReport = new VfoxDoctorReport(
                Healthy: false,
                Issues:
                [
                    new VfoxDoctorIssue("bad.rooted", VfoxDoctorSeverity.Warning, "rooted stem", SdkName: Path.Combine(sandbox.RootDirectory, "outside")),
                    new VfoxDoctorIssue("bad.traversal", VfoxDoctorSeverity.Warning, "traversal stem", SdkName: @"..\outside"),
                    new VfoxDoctorIssue("bad.slash", VfoxDoctorSeverity.Warning, "slash stem", SdkName: "dir/outside"),
                    new VfoxDoctorIssue("bad.dot", VfoxDoctorSeverity.Warning, "dot stem", SdkName: "."),
                    new VfoxDoctorIssue("bad.dotdot", VfoxDoctorSeverity.Warning, "dotdot stem", SdkName: ".."),
                ],
                RawOutput: "{}",
                ParsedFromJson: true),
        };

        var analyzer = new PathConflictAnalyzer(
            pathProvider,
            scoopResolver,
            vfoxResolver,
            freshProvider,
            fakeVfox,
            CreateSettingsStore(pathProvider, sandbox.TimeProvider),
            sandbox.TimeProvider,
            () => envVars);

        var result = await analyzer.AnalyzeAsync(
            ["mytool", "safe", @"..\outside", outsideExe],
            ct);
        Assert.True(result.TryGetSuccess(out var report));

        var onlyConflict = Assert.Single(report.Conflicts);
        Assert.Equal("safe", onlyConflict.CommandName);
        Assert.Equal(PathEntryOrigin.SystemOrUser, onlyConflict.WinningEntry.Origin);
        Assert.Equal(Path.Combine(dir1, "safe.exe"), onlyConflict.WinningEntry.FilePath, ignoreCase: true);
        Assert.DoesNotContain(report.Conflicts, static c => string.Equals(c.CommandName, "mytool", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Conflicts, static c => c.CommandName.Contains("outside", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SupportBundleExporterSanitizesJsonEscapesCapsBudgetClampsWindowAndSortsLogs()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var xdgConfigDir = Path.Combine(sandbox.UserProfileDirectory, ".config");
        var scoopBinDir = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(scoopBinDir);
        await File.WriteAllTextAsync(
            Path.Combine(scoopBinDir, "scoop.ps1"),
            "if ($args.Count -ge 1 -and $args[0] -eq 'checkup') {\n    Write-Output 'WARN  Scoop external checkup Bearer abc123secrettoken'\n}\n",
            Utf8NoBom,
            ct);
        Directory.CreateDirectory(Path.Combine(xdgConfigDir, "scoop"));
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(pathProvider.LogsDirectory);
        Directory.CreateDirectory(pathProvider.DataRoot);

        var profileKey = $"{sandbox.UserProfileDirectory}\\custom".Replace("\\", "\\\\", StringComparison.Ordinal);
        var profileVal = $"{sandbox.UserProfileDirectory}\\bin\\tool.exe".Replace("\\", "\\\\", StringComparison.Ordinal);
        var escapedCredJson = $$"""
            {
              "proxy": "https://user:\u0073\u0065\u0063\u0072\u0065\u0074@proxy.corp:8080",
              "{{profileKey}}": "{{profileVal}}"
            }
            """;
        var scoopConfigPath = Path.Combine(xdgConfigDir, "scoop", "config.json");
        await File.WriteAllTextAsync(scoopConfigPath, escapedCredJson, Utf8NoBom, ct);

        // Two same-day logs: seq 0 has NEWER LastWriteUtc than seq 2 -> must win log budget priority;
        // a future-dated log (20261209 when exportedAtUtc is 2026-12-08) MUST be excluded.
        var logOlderSeq2 = Path.Combine(pathProvider.LogsDirectory, "winrack-gui-20261208-002.log");
        var logNewerSeq0 = Path.Combine(pathProvider.LogsDirectory, "winrack-cli-20261208.log");
        var logFutureDate = Path.Combine(pathProvider.LogsDirectory, "winrack-gui-20261209.log");
        await File.WriteAllTextAsync(logOlderSeq2, "OLDER_SEQ2_ENTRY_PAYLOAD_LINE_1234567890\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(logNewerSeq0, "NEWER_LASTWRITE_SEQ0_PAYLOAD_LINE_123456\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(logFutureDate, "FUTURE_CLOCK_SKEW_LOG_LINE\n", Utf8NoBom, ct);
        var baseTime = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(logOlderSeq2, baseTime.AddMinutes(-10));
        File.SetLastWriteTimeUtc(logNewerSeq0, baseTime);
        File.SetLastWriteTimeUtc(logFutureDate, baseTime.AddDays(1));

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = sandbox.RootDirectory,
            ["XDG_CONFIG_HOME"] = xdgConfigDir,
            ["SCOOP"] = scoopRoot,
            ["VFOX_HOME"] = vfoxHome,
        };

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var realScoopAdapter = new ScoopPowerShellAdapter(
            scoopResolver,
            new CliWrapProcessRunner(new Win32FreshEnvironmentProvider(), sandbox.TimeProvider),
            lockManager);
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, realScoopAdapter, sandbox.TimeProvider);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var vfoxResolver = new VfoxPathResolver(
            new FakeProcessRunner(),
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "missing-vfox.cmd");
        var analyzer = new PathConflictAnalyzer(pathProvider, scoopResolver, vfoxResolver, freshProvider, null, settingsStore, sandbox.TimeProvider, () => envVars);
        var catalogService = new ShortcutCatalogService(pathProvider, lockManager, new NativeShortcutFileService(), new AliasCollisionDetector(pathProvider), AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);
        var exporter = new SupportBundleExporter(pathProvider, scoopResolver, vfoxResolver, checkupEngine, analyzer, catalogService, null, settingsStore, scoopScanner, sandbox.TimeProvider, sandbox.UserProfileDirectory);

        // Exceeding 10 MiB hard cap returns ValidationFailed cleanly.
        var overCapPath = Path.Combine(sandbox.RootDirectory, "overcap.zip");
        Assert.Equal(
            WinRackErrorCode.ValidationFailed,
            GetFailureCode(await exporter.ExportAsync(overCapPath, new SupportBundleExportOptions(MaxRawLogBytes: SupportBundleExportOptions.DefaultMaxRawLogBytes + 1), ct)));

        // Huge LogWindowDays clamps cleanly; external notices export via real scoop.ps1; absent vfox reports null isVersionSupported; newer LastWriteUtc wins small budget; future-dated log excluded.
        var zipPath = Path.Combine(sandbox.RootDirectory, "sanitized.zip");
        var singleLogBudget = (int)new FileInfo(logNewerSeq0).Length;
        var exportResult = await exporter.ExportAsync(
            zipPath,
            new SupportBundleExportOptions(LogWindowDays: int.MaxValue, MaxRawLogBytes: singleLogBudget, IncludeExternalScoopCheckup: true),
            ct);
        Assert.True(exportResult.TryGetSuccess(out var exported));
        Assert.Equal(1, exported.IncludedLogFileCount);

        await using (var archive = await ZipFile.OpenReadAsync(zipPath, ct))
        {
            Assert.NotNull(archive.GetEntry("logs/winrack-cli-20261208.log"));
            Assert.Null(archive.GetEntry("logs/winrack-gui-20261208-002.log"));
            Assert.Null(archive.GetEntry("logs/winrack-gui-20261209.log"));

            await using var cfgStream = await archive.GetEntry("configs/scoop-config.json")!.OpenAsync(ct);
            using var cfgJson = await JsonDocument.ParseAsync(cfgStream, cancellationToken: ct);
            var proxyVal = cfgJson.RootElement.GetProperty("proxy").GetString()!;
            Assert.DoesNotContain("secret", proxyVal, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\u0073", proxyVal, StringComparison.OrdinalIgnoreCase);

            var decodedProps = cfgJson.RootElement.EnumerateObject()
                .ToDictionary(static p => p.Name, static p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
            Assert.True(decodedProps.TryGetValue("<USERPROFILE>\\custom", out var anonymizedVal));
            Assert.Equal("<USERPROFILE>\\bin\\tool.exe", anonymizedVal);
            var cfgRawText = cfgJson.RootElement.GetRawText();
            Assert.DoesNotContain(sandbox.UserProfileDirectory, cfgRawText, StringComparison.OrdinalIgnoreCase);

            await using var envStream = await archive.GetEntry("environment.json")!.OpenAsync(ct);
            using var envJson = await JsonDocument.ParseAsync(envStream, cancellationToken: ct);
            Assert.Equal(JsonValueKind.Null, envJson.RootElement.GetProperty("vfox").GetProperty("isVersionSupported").ValueKind);

            await using var docStream = await archive.GetEntry("doctor.json")!.OpenAsync(ct);
            using var docJson = await JsonDocument.ParseAsync(docStream, cancellationToken: ct);
            var notices = docJson.RootElement.GetProperty("externalCheckupNotices");
            Assert.Equal(1, notices.GetArrayLength());
            Assert.DoesNotContain("abc123secrettoken", notices[0].GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        // Duplicate-key JSON config and oversized (>1 MiB) YAML config are omitted cleanly without failing export;
        // Exporter with settingsStore: null still reads settings.json read-only from pathProvider.
        var customSettingsScoop = Path.Combine(sandbox.RootDirectory, "custom-scoop-from-disk");
        Directory.CreateDirectory(Path.Combine(customSettingsScoop, "apps", "scoop", "current"));
        await settingsStore.SaveAsync(
            WinRackSettings.CreateDefault() with { CustomScoopRoot = customSettingsScoop },
            recordSnapshot: false,
            cancellationToken: ct);
        await File.WriteAllTextAsync(scoopConfigPath, "{\"proxy\":\"https://a:b@h:1\",\"proxy\":\"https://c:d@h:2\"}", Utf8NoBom, ct);
        var oversizedYamlPath = Path.Combine(vfoxHome, "config.yaml");
        await File.WriteAllTextAsync(
            oversizedYamlPath,
            $"# {new string('y', 1024 * 1024 + 64)}\nproxy:\n  url: https://tokensecret@proxy.internal\n",
            Utf8NoBom,
            ct);

        var exporterNoStore = new SupportBundleExporter(pathProvider, scoopResolver, vfoxResolver, checkupEngine, analyzer, catalogService, null, settingsStore: null, scoopScanner, sandbox.TimeProvider, sandbox.UserProfileDirectory);
        var dupAndYamlZip = Path.Combine(sandbox.RootDirectory, "dup-and-yaml.zip");
        Assert.True((await exporterNoStore.ExportAsync(dupAndYamlZip, cancellationToken: ct)).IsSuccess);
        await using (var dupArchive = await ZipFile.OpenReadAsync(dupAndYamlZip, ct))
        {
            Assert.Null(dupArchive.GetEntry("configs/scoop-config.json"));
            Assert.Null(dupArchive.GetEntry("configs/vfox-shared-config.yaml"));

            await using var envStream2 = await dupArchive.GetEntry("environment.json")!.OpenAsync(ct);
            using var envJson2 = await JsonDocument.ParseAsync(envStream2, cancellationToken: ct);
            Assert.Equal(customSettingsScoop, envJson2.RootElement.GetProperty("scoop").GetProperty("userRoot").GetString());
        }

        // Unparseable JSON config is omitted instead of shipped corrupted.
        await File.WriteAllTextAsync(scoopConfigPath, "{ invalid json", Utf8NoBom, ct);
        var badJsonZip = Path.Combine(sandbox.RootDirectory, "invalid-cfg.zip");
        Assert.True((await exporter.ExportAsync(badJsonZip, cancellationToken: ct)).IsSuccess);
        await using var badJsonArchive = await ZipFile.OpenReadAsync(badJsonZip, ct);
        Assert.Null(badJsonArchive.GetEntry("configs/scoop-config.json"));

        // Invalid destination paths (existing directory, UNC, relative, or parent is an existing file) are rejected cleanly.
        var dirDest = Path.Combine(sandbox.RootDirectory, "existing-dir-dest");
        Directory.CreateDirectory(dirDest);
        var fileAsParent = Path.Combine(sandbox.RootDirectory, "file-parent");
        await File.WriteAllTextAsync(fileAsParent, "not-a-directory", Utf8NoBom, ct);

        Assert.True((await exporter.ExportAsync(dirDest, cancellationToken: ct)).IsFailure);
        Assert.True((await exporter.ExportAsync(@"\\server\share\bundle.zip", cancellationToken: ct)).IsFailure);
        Assert.True((await exporter.ExportAsync("relative-bundle.zip", cancellationToken: ct)).IsFailure);
        Assert.True((await exporter.ExportAsync(Path.Combine(fileAsParent, "bundle.zip"), cancellationToken: ct)).IsFailure);
    }

    [Fact]
    public async Task BootstrapOrchestratorEnforcesSchemaStopPartialScoopLockGitReadinessAndStep4Proxy()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var vfoxCurrent = Path.Combine(scoopRoot, "apps", "vfox", "current");
        var vfoxExe = Path.Combine(vfoxCurrent, "vfox.cmd");
        var shimDir = Path.Combine(scoopRoot, "shims");

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
            ["PATH"] = $"{vfoxCurrent};{shimDir}",
        };

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        var settingsStore = CreateSettingsStore(pathProvider, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var realRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider(), sandbox.TimeProvider);
        var realScoopExecutor = new ScoopPowerShellAdapter(scoopResolver, realRunner, lockManager);
        var scoopCallsLog = Path.Combine(sandbox.RootDirectory, "scoop-calls.log");
        var scoopFailFlag = Path.Combine(sandbox.RootDirectory, "fail-scoop.flag");
        var checkupEngine = new CheckupEngine(
            [new BaselineAria2Rule(realScoopExecutor, scoopConfigStore)],
            scoopResolver,
            scoopScanner,
            scoopConfigStore,
            settingsStore,
            pathProvider,
            realScoopExecutor,
            sandbox.TimeProvider);

        var bootstrapAttempts = 0;
        var bootstrapNetworkRunner = new FakeProcessRunner
        {
            Handler = request =>
            {
                if (request.Arguments.Any(static a => a.Contains("get.scoop.sh", StringComparison.Ordinal)))
                {
                    bootstrapAttempts++;
                    Assert.Contains("-File", request.Arguments);
                    var scriptPath = request.Arguments[^1];
                    Assert.True(File.Exists(scriptPath));
                    Assert.DoesNotContain(request.Arguments, static arg => arg.Contains("s3cr3tpw", StringComparison.Ordinal));
                    Assert.NotNull(request.AdditionalEnvironmentVariables);
                    Assert.Equal("http://alice:s3cr3tpw@proxy.local:8888", request.AdditionalEnvironmentVariables!["HTTPS_PROXY"]);
                    return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5))));
                }

                return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5))));
            },
        };

        var freshProvider = new Win32FreshEnvironmentProvider(
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = envVars["PATH"]! },
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var vfoxResolver = new VfoxPathResolver(
            realRunner,
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "vfox.cmd",
            useFreshEnvironment: false);

        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            realScoopExecutor,
            checkupEngine,
            vfoxResolver,
            bootstrapNetworkRunner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            maxScoopInstallAttempts: 1,
            retryDelay: TimeSpan.Zero,
            lockManager: lockManager,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                ScoopScriptDownloader: async (dest, _, token) =>
                {
                    await File.WriteAllTextAsync(dest, "# mock get.scoop.sh\n", Utf8NoBom, token);
                    return WinRackResult.Ok();
                },
                TempDirectoryOverride: Path.Combine(sandbox.RootDirectory, "bootstrap-temp")));

        // 1. UnsupportedSchemaVersion stops immediately before running Scoop bootstrap and preserves disk file.
        Directory.CreateDirectory(Path.GetDirectoryName(pathProvider.SettingsFilePath)!);
        await File.WriteAllTextAsync(pathProvider.SettingsFilePath, "{\"schemaVersion\":999}\n", Utf8NoBom, ct);
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, GetFailureCode(await orchestrator.ExecuteAsync(cancellationToken: ct)));
        Assert.Equal(0, bootstrapAttempts);
        Assert.Contains("999", await File.ReadAllTextAsync(pathProvider.SettingsFilePath, Utf8NoBom, ct), StringComparison.Ordinal);

        File.Delete(pathProvider.SettingsFilePath);
        Assert.True((await settingsStore.SaveAsync(WinRackSettings.CreateDefault() with { CustomScoopRoot = scoopRoot }, recordSnapshot: false, cancellationToken: ct)).IsSuccess);

        // 2. Partial Scoop dir (missing bin/scoop.ps1) invokes bootstrap and fails when script does not produce scoop.ps1.
        Directory.CreateDirectory(Path.Combine(scoopRoot, "apps", "scoop", "current"));
        var partialRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                TransientProxyUrl = "http://alice:s3cr3tpw@proxy.local:8888",
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(partialRun.TryGetSuccess(out var partialReport));
        Assert.Equal(1, bootstrapAttempts);
        Assert.False(partialReport.Succeeded);
        Assert.False(partialReport.ScoopReady);
        Assert.Equal("Configured transient environment proxy (http://***@proxy.local:8888).", partialReport.Steps[0].Summary);

        // 3. External LockDomain.Scoop lease in an independent async flow blocks Step 2 Scoop install with LockBusy.
        static Task<WinRackResult<BootstrapReport>> ExecuteDetachedAsync(
            IBootstrapOrchestrator target,
            BootstrapOptions opts,
            CancellationToken token)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(async () => await target.ExecuteAsync(opts, token), token);
            }
        }

        var externalLockMgr = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var heldLease = await externalLockMgr.AcquireAsync(LockDomain.Scoop, "external-hold", cancellationToken: ct);
        Assert.True(heldLease.TryGetSuccess(out var scoopLease));
        await using (scoopLease)
        {
            var busyRun = await ExecuteDetachedAsync(
                orchestrator,
                new BootstrapOptions { EnableLongPaths = false, EnableDeveloperMode = false, SelectedBaselineRuleIds = [], MarkOnboardingCompleted = false },
                ct);
            Assert.True(busyRun.TryGetSuccess(out var busyReport));
            Assert.False(busyReport.Succeeded);
            Assert.Equal(WinRackErrorCode.LockBusy, busyReport.Steps[1].ErrorCode);
        }

        // 4. Before Scoop is ready, InstallGitIfMissing=true degrades cleanly with unavailable Scoop warning;
        //    then create scoop.ps1 + vfox 1.1.0 without git.exe -> InstallGitIfMissing=false warns & degrades Step 3.
        Directory.CreateDirectory(vfoxCurrent);
        await File.WriteAllTextAsync(vfoxExe, "@echo off\r\necho vfox version 1.1.0\r\n", Utf8NoBom, ct);
        var gitNoScoopRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallScoopIfMissing = false,
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(gitNoScoopRun.TryGetSuccess(out var gitNoScoopReport));
        Assert.True(gitNoScoopReport.Succeeded);
        Assert.Contains(gitNoScoopReport.Warnings, static w => w.Message.Contains("Scoop is unavailable", StringComparison.OrdinalIgnoreCase));

        var scoopBin = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(scoopBin);
        var escapedCallsLog = scoopCallsLog.Replace("'", "''", StringComparison.Ordinal);
        var escapedFailFlag = scoopFailFlag.Replace("'", "''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            Path.Combine(scoopBin, "scoop.ps1"),
            $$"""
            $line = ($args -join ' ') + '|' + $env:HTTPS_PROXY
            Add-Content -LiteralPath '{{escapedCallsLog}}' -Value $line -Encoding UTF8
            if (Test-Path -LiteralPath '{{escapedFailFlag}}') { exit 1 }
            exit 0
            """,
            Utf8NoBom,
            ct);

        var noGitRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallGitIfMissing = false,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(noGitRun.TryGetSuccess(out var noGitReport));
        Assert.True(noGitReport.Succeeded);
        Assert.Equal(BootstrapStepStatus.Degraded, noGitReport.Steps[2].Status);
        Assert.Contains(noGitReport.Warnings, static w => w.Message.Contains("git.exe", StringComparison.OrdinalIgnoreCase));

        // 4b. Failing/non-zero 'scoop install main/git' via real scoop.ps1 degrades cleanly without aborting onboarding.
        await File.WriteAllTextAsync(scoopFailFlag, "fail", Utf8NoBom, ct);
        var gitNonZeroRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(gitNonZeroRun.TryGetSuccess(out var gitNonZeroReport));
        Assert.True(gitNonZeroReport.Succeeded);
        Assert.Equal(BootstrapStepStatus.Degraded, gitNonZeroReport.Steps[2].Status);
        Assert.Contains(gitNonZeroReport.Warnings, static w => w.Message.Contains("exited with code 1", StringComparison.OrdinalIgnoreCase));
        File.Delete(scoopFailFlag);

        var failingGitCheckup = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, new FailingResultScoopExecutor(), sandbox.TimeProvider);
        var failingGitOrchestrator = new BootstrapOrchestrator(
            scoopResolver,
            new FailingResultScoopExecutor(),
            failingGitCheckup,
            vfoxResolver,
            bootstrapNetworkRunner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => null,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null);
        var gitErrorRun = await failingGitOrchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(gitErrorRun.TryGetSuccess(out var gitErrorReport));
        Assert.Equal(BootstrapStepStatus.Degraded, gitErrorReport.Steps[2].Status);

        // 5. InstallGitIfMissing=true installs main/git with proxyEnv AND Step 4 ApplyFixAsync forwards proxyEnv to BaselineAria2Rule.
        if (File.Exists(scoopCallsLog))
        {
            File.Delete(scoopCallsLog);
        }

        var withGitRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                TransientProxyUrl = "http://alice:s3cr3tpw@proxy.local:8888",
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [BaselineAria2Rule.CanonicalRuleId],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(withGitRun.TryGetSuccess(out var withGitReport));
        Assert.True(withGitReport.Succeeded);

        var recordedCalls = await File.ReadAllLinesAsync(scoopCallsLog, Utf8NoBom, ct);
        Assert.Contains(recordedCalls, static line => line.Contains("install main/git|http://alice:s3cr3tpw@proxy.local:8888", StringComparison.Ordinal));
        Assert.Contains(recordedCalls, static line => line.Contains("install main/aria2|http://alice:s3cr3tpw@proxy.local:8888", StringComparison.Ordinal));

        // 6. Git discovered via PATH fallback (skipping non-local UNC segment) skips main/git installation.
        var customPathGitDir = Path.Combine(sandbox.RootDirectory, "path-git");
        Directory.CreateDirectory(customPathGitDir);
        await File.WriteAllTextAsync(Path.Combine(customPathGitDir, "git.exe"), "stub", Utf8NoBom, ct);
        envVars["PATH"] = $@"\\unc\ignored;{vfoxCurrent};{customPathGitDir}";
        File.Delete(scoopCallsLog);
        var pathGitRun = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(pathGitRun.TryGetSuccess(out var pathGitReport));
        Assert.True(pathGitReport.Succeeded);
        Assert.False(File.Exists(scoopCallsLog));

        // 7. Cancelling during Step 3 Git install and Step 4 baseline fix propagates Cancelled instead of degrading silently.
        envVars["PATH"] = $"{vfoxCurrent};{shimDir}";
        using var gitCancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gitCancelled = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                InstallGitIfMissing = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
                OnProgress = p =>
                {
                    if (p.Step == BootstrapStepKind.PrerequisitesAndVfox &&
                        p.Message.Contains("Installing Git", StringComparison.Ordinal))
                    {
                        gitCancelCts.Cancel();
                    }
                },
            },
            gitCancelCts.Token);
        Assert.Equal(WinRackErrorCode.Cancelled, GetFailureCode(gitCancelled));

        envVars["PATH"] = $@"\\unc\ignored;{vfoxCurrent};{customPathGitDir}";
        using var step4CancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var step4Cancelled = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                SelectedBaselineRuleIds = [BaselineAria2Rule.CanonicalRuleId],
                MarkOnboardingCompleted = false,
                OnProgress = p =>
                {
                    if (p.Step == BootstrapStepKind.ApplyBaselines &&
                        p.Message.Contains("Applying baseline", StringComparison.Ordinal))
                    {
                        step4CancelCts.Cancel();
                    }
                },
            },
            step4CancelCts.Token);
        Assert.Equal(WinRackErrorCode.Cancelled, GetFailureCode(step4Cancelled));
    }

    [Fact]
    public void ServiceCollectionRegistersAllCoreOrchestrationServices()
    {
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Gui);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackCoreOrchestration();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<HeadlessPolicyGuard>());
        Assert.NotNull(provider.GetRequiredService<IPathConflictAnalyzer>());
        Assert.NotNull(provider.GetRequiredService<ISupportBundleExporter>());
        Assert.NotNull(provider.GetRequiredService<IBootstrapOrchestrator>());
        Assert.NotNull(provider.GetRequiredService<IFreshEnvironmentLauncher>());
    }

    private static WinRackSettingsStore CreateSettingsStore(IWinRackPathProvider pathProvider, TimeProvider timeProvider)
    {
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, timeProvider);
        return new WinRackSettingsStore(pathProvider, lockManager, AtomicFileWriter.Default, timeProvider: timeProvider);
    }

    private static void CreateScoopBucketWithGitOrigin(
        string scoopRoot,
        string bucketName,
        string originUrl,
        IEnumerable<string> packageNames)
    {
        var bucketRoot = Path.Combine(scoopRoot, "buckets", bucketName);
        var gitDir = Path.Combine(bucketRoot, ".git");
        var manifestDir = Path.Combine(bucketRoot, "bucket");
        Directory.CreateDirectory(gitDir);
        Directory.CreateDirectory(manifestDir);

        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "0123456789abcdef0123456789abcdef01234567\n", Utf8NoBom);
        File.WriteAllText(
            Path.Combine(gitDir, "config"),
            $"[remote \"origin\"]\n\turl = {originUrl}\n",
            Utf8NoBom);

        foreach (var pkg in packageNames)
        {
            File.WriteAllText(Path.Combine(manifestDir, $"{pkg}.json"), "{\"version\":\"1.0.0\"}\n", Utf8NoBom);
        }
    }

    private static WinRackErrorCode GetFailureCode<T>(WinRackResult<T> result)
    {
        Assert.True(result.TryGetFailure(out var failure));
        return failure.Code;
    }

    private static WinRackErrorCode GetFailureCode(WinRackResult result)
    {
        Assert.True(result.TryGetFailure(out var failure));
        return failure.Code;
    }

    private static async Task WaitForFileContentAsync(string filePath, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            if (File.Exists(filePath) && new FileInfo(filePath).Length > 0)
            {
                return;
            }

            await Task.Delay(50, ct);
        }

        Assert.Fail($"Expected real child process to write output file '{filePath}'.");
    }

    public sealed class FakeProcessRunner : IProcessRunner
    {
        public Func<ProcessExecutionRequest, ValueTask<WinRackResult<ProcessExecutionResult>>>? Handler { get; set; }

        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Handler is not null)
            {
                return Handler(request);
            }

            return ValueTask.FromResult(WinRackResult.Ok(
                new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5))));
        }
    }

    public sealed class FakeScoopExecutor : IScoopCommandExecutor
    {
        public List<IReadOnlyList<string>> ExecutedCommands { get; } = [];

        public int NextExitCode { get; set; }

        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ExecutedCommands.Add([.. scoopArguments]);
            return ValueTask.FromResult(WinRackResult.Ok(
                new ScoopCommandExecutionResult(NextExitCode, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10))));
        }
    }

    public sealed class CallbackScoopExecutor(Action<IReadOnlyList<string>> callback) : IScoopCommandExecutor
    {
        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            callback([.. scoopArguments]);
            return ValueTask.FromResult(WinRackResult.Ok(
                new ScoopCommandExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10))));
        }
    }

    public sealed class FailingResultScoopExecutor : IScoopCommandExecutor
    {
        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.NetworkError,
                "Simulated Scoop network failure."));
    }

    public sealed class FakeVfoxService : IVfoxService
    {
        public VfoxDoctorReport? NextDoctorReport { get; set; }

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<VfoxEnvironmentInfo>(WinRackErrorCode.VfoxNotFound, "Not installed."));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(string pluginName, string? sourceUrl = null, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall = false, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(string sdkName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(string? sdkName = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(string sdkName, string aliasName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(string sdkName, string aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(string sdkName, string versionLabel, string directoryPath, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
            => NextDoctorReport is not null
                ? ValueTask.FromResult(WinRackResult.Ok(NextDoctorReport))
                : ValueTask.FromResult(WinRackResult.Fail<VfoxDoctorReport>(WinRackErrorCode.VfoxNotFound, "Missing."));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }

    public sealed class DenyingElevationHelper : IElevationHelper
    {
        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ElevatedActionResponse>(
                WinRackErrorCode.ElevationDenied,
                "UAC cancelled by user."));
    }

    public sealed class FailingElevationHelper : IElevationHelper
    {
        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ElevatedActionResponse>(
                WinRackErrorCode.GeneralError,
                "Simulated UAC pipe error."));
    }
}
