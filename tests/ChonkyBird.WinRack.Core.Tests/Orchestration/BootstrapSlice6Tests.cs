using System.Net;
using System.Net.Http;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using Xunit;
using ProcessOutputLine = ChonkyBird.WinRack.Core.Foundation.Execution.ProcessOutputLine;

namespace ChonkyBird.WinRack.Core.Tests.Orchestration;

public sealed class BootstrapSlice6Tests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public void BootstrapOrchestratorValidatesNtfsAndNonNestingDirectories()
    {
        static (bool IsFixed, string? DriveFormat) FixedNtfs(string _) => (true, "NTFS");
        static (bool IsFixed, string? DriveFormat) Fat32Drive(string _) => (true, "FAT32");
        static (bool IsFixed, string? DriveFormat) RemovableDrive(string _) => (false, "NTFS");

        var valid = BootstrapOrchestrator.ValidateDirectorySelections(
            @"D:\Applications\Scoop",
            @"D:\Applications\ScoopGlobal",
            @"D:\Applications\vfox-sdks",
            enableVfox: true,
            driveInspector: FixedNtfs);
        Assert.True(valid.IsValid);
        Assert.Equal(@"D:\Applications\Scoop", valid.NormalizedScoopDir);
        Assert.Equal(@"D:\Applications\ScoopGlobal", valid.NormalizedScoopGlobalDir);
        Assert.Equal(@"D:\Applications\vfox-sdks", valid.NormalizedVfoxSdkPath);

        // Rejects UNC, relative, non-NTFS, and removable drives.
        var unc = BootstrapOrchestrator.ValidateDirectorySelections(@"\\server\share\scoop", null, null, true, FixedNtfs);
        Assert.False(unc.IsValid);
        Assert.NotNull(unc.ScoopDirError);

        var fat32 = BootstrapOrchestrator.ValidateDirectorySelections(@"D:\Scoop", null, null, true, Fat32Drive);
        Assert.False(fat32.IsValid);
        Assert.Contains("NTFS", fat32.ScoopDirError, StringComparison.OrdinalIgnoreCase);

        var removable = BootstrapOrchestrator.ValidateDirectorySelections(null, @"E:\ScoopGlobal", null, true, RemovableDrive);
        Assert.False(removable.IsValid);
        Assert.NotNull(removable.ScoopGlobalDirError);

        // Rejects nested Scoop global inside Scoop user and nested vfox SDK inside Scoop user/global.
        var nestedGlobal = BootstrapOrchestrator.ValidateDirectorySelections(
            @"D:\Applications\Scoop",
            @"D:\Applications\Scoop\global",
            null,
            enableVfox: true,
            driveInspector: FixedNtfs);
        Assert.False(nestedGlobal.IsValid);
        Assert.NotNull(nestedGlobal.ScoopGlobalDirError);

        var nestedVfoxInScoop = BootstrapOrchestrator.ValidateDirectorySelections(
            @"D:\Applications\Scoop",
            null,
            @"D:\Applications\Scoop\sdks",
            enableVfox: true,
            driveInspector: FixedNtfs);
        Assert.False(nestedVfoxInScoop.IsValid);
        Assert.NotNull(nestedVfoxInScoop.VfoxSdkPathError);

        var nestedVfoxInGlobal = BootstrapOrchestrator.ValidateDirectorySelections(
            @"D:\Applications\Scoop",
            @"D:\Applications\ScoopGlobal",
            @"D:\Applications\ScoopGlobal\vfox",
            enableVfox: true,
            driveInspector: FixedNtfs);
        Assert.False(nestedVfoxInGlobal.IsValid);
        Assert.NotNull(nestedVfoxInGlobal.VfoxSdkPathError);

        // Disabling vfox skips invalid vfox SDK path validation cleanly.
        var vfoxSkipped = BootstrapOrchestrator.ValidateDirectorySelections(
            @"D:\Applications\Scoop",
            @"D:\Applications\ScoopGlobal",
            @"\\unc\ignored",
            enableVfox: false,
            driveInspector: FixedNtfs);
        Assert.True(vfoxSkipped.IsValid);
        Assert.Null(vfoxSkipped.VfoxSdkPathError);

        Assert.False(BootstrapOrchestrator.ArePathsNestedOrEqual(string.Empty, @"C:\Scoop"));
        Assert.True(BootstrapOrchestrator.IsFixedNtfsDrive(Path.GetPathRoot(Environment.SystemDirectory)!));
    }

    [Fact]
    public async Task BootstrapOrchestratorDownloadsTempScriptPassesDiscreteDirArgsAndCleansUpInFinally()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        var tempDir = Path.Combine(sandbox.RootDirectory, "bootstrap-temp");
        var customScoopDir = Path.Combine(sandbox.RootDirectory, "Apps", "Scoop");
        var customGlobalDir = Path.Combine(sandbox.RootDirectory, "Apps", "ScoopGlobal");

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var settingsStore = new WinRackSettingsStore(pathProvider, lockManager, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var fakeExecutor = new OrchestrationAndSecurityTests.FakeScoopExecutor();
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, fakeExecutor, sandbox.TimeProvider);

        string? capturedTempScript = null;
        IReadOnlyList<string>? capturedArgs = null;
        var downloadAttempts = 0;

        var runner = new OrchestrationAndSecurityTests.FakeProcessRunner
        {
            Handler = req =>
            {
                capturedArgs = req.Arguments;
                var fileIdx = req.Arguments.ToList().IndexOf("-File");
                Assert.True(fileIdx >= 0 && fileIdx + 1 < req.Arguments.Count);
                capturedTempScript = req.Arguments[fileIdx + 1];
                Assert.True(File.Exists(capturedTempScript));

                var scoopBin = Path.Combine(customScoopDir, "apps", "scoop", "current", "bin");
                Directory.CreateDirectory(scoopBin);
                File.WriteAllText(Path.Combine(scoopBin, "scoop.ps1"), "# mock\n", Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(customScoopDir, "shims"));
                File.WriteAllText(Path.Combine(customScoopDir, "shims", "git.exe"), "stub", Utf8NoBom);
                return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(5))));
            },
        };

        var vfoxResolver = new VfoxPathResolver(
            runner,
            environmentVariableReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: sandbox.RootDirectory,
            executableFileName: "missing-vfox.cmd",
            useFreshEnvironment: false);

        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            fakeExecutor,
            checkupEngine,
            vfoxResolver,
            runner,
            settingsStore,
            sandbox.TimeProvider,
            powerShellResolver: () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            maxScoopInstallAttempts: 2,
            retryDelay: TimeSpan.Zero,
            lockManager: lockManager,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                ScoopScriptDownloader: async (dest, _, token) =>
                {
                    downloadAttempts++;
                    if (downloadAttempts == 1)
                    {
                        return WinRackResult.Fail(WinRackErrorCode.NetworkError, "Transient download failure.");
                    }

                    await File.WriteAllTextAsync(dest, "# official scoop script\n", Utf8NoBom, token);
                    return WinRackResult.Ok();
                },
                DriveInspector: _ => (true, "NTFS"),
                TempDirectoryOverride: tempDir));

        var result = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                CustomScoopDir = customScoopDir,
                CustomScoopGlobalDir = customGlobalDir,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = false,
                SelectedBaselineRuleIds = [],
            },
            ct);

        Assert.True(result.TryGetSuccess(out var report));
        Assert.True(report.Succeeded);
        Assert.True(report.ScoopReady);
        Assert.False(report.VfoxReady);
        Assert.False(report.VfoxDegraded);
        Assert.Empty(report.Warnings);
        Assert.Equal(2, downloadAttempts);
        Assert.NotNull(capturedArgs);
        Assert.Contains("-ScoopDir", capturedArgs);
        Assert.Contains(Path.GetFullPath(customScoopDir), capturedArgs);
        Assert.Contains("-ScoopGlobalDir", capturedArgs);
        Assert.Contains(Path.GetFullPath(customGlobalDir), capturedArgs);

        // Ephemeral script MUST be deleted unconditionally in finally.
        Assert.NotNull(capturedTempScript);
        Assert.False(File.Exists(capturedTempScript));
        Assert.Empty(Directory.GetFiles(tempDir, "*.ps1"));

        // Custom Scoop root persisted so live session sees it immediately without restart.
        var loaded = await settingsStore.LoadAsync(ct);
        Assert.True(loaded.TryGetSuccess(out var savedSettings));
        Assert.Equal(Path.GetFullPath(customScoopDir), savedSettings.Settings.CustomScoopRoot);

        // Invalid custom directory stops before executing any steps.
        var badDirResult = await orchestrator.ExecuteAsync(
            new BootstrapOptions { CustomScoopDir = @"\\unc\bad" },
            ct);
        Assert.True(badDirResult.TryGetFailure(out var badDirFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badDirFailure.Code);
    }

    [Fact]
    public async Task BootstrapOrchestratorExecutesExtendedStep3AndStep4OrchestrationWithGracefulDegradation()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var pathProvider = sandbox.CreatePathProvider(allowCustomHome: true);
        pathProvider.EnsureDirectoriesExist();

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopBin = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        var scoopShims = Path.Combine(scoopRoot, "shims");
        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var vfoxSdkPath = Path.Combine(sandbox.RootDirectory, "vfox-sdks");
        var vfoxCmd = Path.Combine(scoopShims, "vfox.cmd");
        var vfoxLog = Path.Combine(sandbox.RootDirectory, "vfox-config.log");
        var xdgConfig = Path.Combine(sandbox.UserProfileDirectory, ".config");
        var profilePath = Path.Combine(sandbox.RootDirectory, "PowerShell", "Microsoft.PowerShell_profile.ps1");

        Directory.CreateDirectory(scoopBin);
        Directory.CreateDirectory(scoopShims);
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(Path.Combine(xdgConfig, "scoop"));
        await File.WriteAllTextAsync(Path.Combine(scoopBin, "scoop.ps1"), "# mock\n", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(scoopShims, "git.exe"), "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(
            vfoxCmd,
            $"@echo off\r\nif \"%1\"==\"--version\" (\r\n  echo vfox version 1.1.1\r\n  exit /b 0\r\n)\r\necho %*>>\"{vfoxLog}\"\r\nexit /b 0\r\n",
            Utf8NoBom,
            ct);

        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
            ["VFOX_HOME"] = vfoxHome,
            ["XDG_CONFIG_HOME"] = xdgConfig,
            ["PATH"] = scoopShims,
        };

        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(pathProvider, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(pathProvider, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopResolver, lockManager, AtomicFileWriter.Default, journal);
        var scoopScanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(pathProvider), sandbox.TimeProvider);
        var freshProvider = new Win32FreshEnvironmentProvider(() => envVars, () => envVars);
        var realRunner = new CliWrapProcessRunner(freshProvider, sandbox.TimeProvider);
        var vfoxResolver = new VfoxPathResolver(
            realRunner,
            freshProvider,
            name => envVars.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "vfox.cmd",
            useFreshEnvironment: false);
        var vfoxRunner = new VfoxCommandRunner(vfoxResolver, realRunner, lockManager, settingsStore, timeProvider: sandbox.TimeProvider);
        var vfoxConfigStore = new VfoxConfigStore(vfoxResolver, vfoxRunner, lockManager, AtomicFileWriter.Default, settingsStore, journal, timeProvider: sandbox.TimeProvider);
        var unifiedProxy = new UnifiedProxyService(scoopResolver, scoopConfigStore, vfoxResolver, vfoxConfigStore, settingsStore, timeProvider: sandbox.TimeProvider);

        var pathRegistrar = new StubUserPathRegistrar();
        var menuRegistrar = new StubContextMenuRegistrar();
        var terminalInspector = new StubTerminalInfraInspector();
        var profileWriter = new ManagedProfileWriter(
            new OrchestrationAndSecurityTests.FakeProcessRunner
            {
                Handler = req =>
                {
                    if (req.Arguments.Any(static a => a.Contains("Get-ExecutionPolicy", StringComparison.Ordinal)))
                    {
                        return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, "CurrentUser=RemoteSigned\n", string.Empty, TimeSpan.FromMilliseconds(5))));
                    }

                    return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, profilePath, string.Empty, TimeSpan.FromMilliseconds(5))));
                },
            },
            AtomicFileWriter.Default,
            journal,
            timeProvider: sandbox.TimeProvider,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(profilePath)));

        var fakeExecutor = new OrchestrationAndSecurityTests.FakeScoopExecutor();
        var checkupEngine = new CheckupEngine([], scoopResolver, scoopScanner, scoopConfigStore, settingsStore, pathProvider, fakeExecutor, sandbox.TimeProvider);

        var orchestrator = new BootstrapOrchestrator(
            scoopResolver,
            fakeExecutor,
            checkupEngine,
            vfoxResolver,
            realRunner,
            settingsStore,
            sandbox.TimeProvider,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                VfoxConfigStore: vfoxConfigStore,
                UnifiedProxyService: unifiedProxy,
                UserPathRegistrar: pathRegistrar,
                ContextMenuRegistrar: menuRegistrar,
                TerminalInfraInspector: terminalInspector,
                ManagedProfileWriter: profileWriter,
                DriveInspector: _ => (true, "NTFS")));

        var res = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                TransientProxyUrl = "http://user:pw@127.0.0.1:7890",
                SaveProxyAsUnified = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = true,
                CustomVfoxSdkPath = vfoxSdkPath,
                DisableVfoxLegacyVersionFile = true,
                EnableVfoxDiagnosticsOnUse = true,
                RegisterRunPath = true,
                RegisterClassicContextMenu = true,
                AppExecutablePath = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe"),
                ContextMenuLabel = "Add to WinRack",
                OptionalTerminalKitPackages = ["starship", "zoxide"],
                AutoWriteManagedProfile = true,
                SelectedBaselineRuleIds = [],
            },
            ct);

        Assert.True(res.TryGetSuccess(out var report));
        Assert.True(report.Succeeded);
        Assert.False(report.CompletedWithDegradations);
        Assert.True(report.VfoxReady);
        Assert.True(report.UnifiedProxySynced);
        Assert.True(report.ManagedProfileWritten);
        Assert.Equal(1, pathRegistrar.EnsureCalls);
        Assert.Equal(1, menuRegistrar.RegisterCalls);
        Assert.Equal(["starship", "zoxide"], terminalInspector.LastInstalledPackages);

        var vfoxCommands = await File.ReadAllTextAsync(vfoxLog, Utf8NoBom, ct);
        Assert.Contains("storage.sdkPath", vfoxCommands, StringComparison.Ordinal);
        Assert.Contains("path.mode baseline", vfoxCommands, StringComparison.Ordinal);
        Assert.Contains("cache.availableHookDuration 24h", vfoxCommands, StringComparison.Ordinal);
        Assert.Contains("legacyVersionFile.enable false", vfoxCommands, StringComparison.Ordinal);
        Assert.Contains("diagnostics.onUse true", vfoxCommands, StringComparison.Ordinal);

        Assert.True(File.Exists(profilePath));
        var profileText = await File.ReadAllTextAsync(profilePath, Utf8NoBom, ct);
        Assert.Contains("starship init powershell", profileText, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", profileText, StringComparison.Ordinal);
        Assert.Contains("zoxide init powershell", profileText, StringComparison.Ordinal);

        // Verify per-module granular $PROFILE opt-ins (vfox-only vs terminal-only).
        File.Delete(profilePath);
        var vfoxOnlyRes = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = true,
                AutoWriteManagedProfile = true,
                AutoWriteVfoxProfile = true,
                AutoWriteTerminalProfile = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(vfoxOnlyRes.TryGetSuccess(out var vfoxOnlyReport));
        Assert.True(vfoxOnlyReport.ManagedProfileWritten);
        var vfoxOnlyText = await File.ReadAllTextAsync(profilePath, Utf8NoBom, ct);
        Assert.Contains("vfox activate pwsh", vfoxOnlyText, StringComparison.Ordinal);
        Assert.DoesNotContain("Set-PSReadLineOption", vfoxOnlyText, StringComparison.Ordinal);

        File.Delete(profilePath);
        var terminalOnlyRes = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = true,
                AutoWriteManagedProfile = true,
                AutoWriteVfoxProfile = false,
                AutoWriteTerminalProfile = true,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(terminalOnlyRes.TryGetSuccess(out var terminalOnlyReport));
        Assert.True(terminalOnlyReport.ManagedProfileWritten);
        var terminalOnlyText = await File.ReadAllTextAsync(profilePath, Utf8NoBom, ct);
        Assert.Contains("Set-PSReadLineOption", terminalOnlyText, StringComparison.Ordinal);
        Assert.DoesNotContain("vfox activate pwsh", terminalOnlyText, StringComparison.Ordinal);

        // Rerunning terminal-only over an existing managed vfox hook preserves vfox instead of wiping it.
        var vfoxSeedRes = await profileWriter.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: false, IncludeVfox: true),
            ensureExecutionPolicy: false,
            ct);
        Assert.True(vfoxSeedRes.IsSuccess);
        var rerunTerminalOnlyRes = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = false,
                AutoWriteManagedProfile = true,
                AutoWriteVfoxProfile = false,
                AutoWriteTerminalProfile = true,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(rerunTerminalOnlyRes.TryGetSuccess(out var rerunTerminalReport));
        Assert.True(rerunTerminalReport.ManagedProfileWritten);
        var rerunTerminalText = await File.ReadAllTextAsync(profilePath, Utf8NoBom, ct);
        Assert.Contains("Set-PSReadLineOption", rerunTerminalText, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", rerunTerminalText, StringComparison.Ordinal);

        // Rerunning vfox-only over an existing managed terminal block preserves PSReadLine + Starship.
        var terminalSeedRes = await profileWriter.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: true, IncludeStarship: true, IncludeVfox: false),
            ensureExecutionPolicy: false,
            ct);
        Assert.True(terminalSeedRes.IsSuccess);
        var rerunVfoxOnlyRes = await orchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = true,
                AutoWriteManagedProfile = true,
                AutoWriteVfoxProfile = true,
                AutoWriteTerminalProfile = false,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);
        Assert.True(rerunVfoxOnlyRes.TryGetSuccess(out var rerunVfoxReport));
        Assert.True(rerunVfoxReport.ManagedProfileWritten);
        var rerunVfoxText = await File.ReadAllTextAsync(profilePath, Utf8NoBom, ct);
        Assert.Contains("Set-PSReadLineOption", rerunVfoxText, StringComparison.Ordinal);
        Assert.Contains("starship init powershell", rerunVfoxText, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", rerunVfoxText, StringComparison.Ordinal);

        // Now verify graceful degradation when optional Step 4 collaborators fail.
        pathRegistrar.NextFailure = WinRackResult.Fail<UserPathMutationResult>(WinRackErrorCode.GeneralError, "path reg fail");
        menuRegistrar.NextFailure = WinRackResult.Fail<ContextMenuMutationResult>(WinRackErrorCode.GeneralError, "menu fail");
        terminalInspector.NextKitFailure = WinRackResult.Fail(WinRackErrorCode.NetworkError, "kit fail");
        var degradedOrchestrator = new BootstrapOrchestrator(
            scoopResolver,
            fakeExecutor,
            checkupEngine,
            vfoxResolver,
            realRunner,
            settingsStore,
            sandbox.TimeProvider,
            retryDelay: TimeSpan.Zero,
            environmentReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            dependencies: new BootstrapOrchestratorDependencies(
                UnifiedProxyService: new FailingUnifiedProxyService(),
                UserPathRegistrar: pathRegistrar,
                ContextMenuRegistrar: menuRegistrar,
                TerminalInfraInspector: terminalInspector,
                ManagedProfileWriter: new FailingProfileWriter(),
                DriveInspector: _ => (true, "NTFS")));

        var degradedRes = await degradedOrchestrator.ExecuteAsync(
            new BootstrapOptions
            {
                TransientProxyUrl = "http://127.0.0.1:7890",
                SaveProxyAsUnified = true,
                EnableLongPaths = false,
                EnableDeveloperMode = false,
                EnableVfox = true,
                RegisterRunPath = true,
                RegisterClassicContextMenu = true,
                AppExecutablePath = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe"),
                OptionalTerminalKitPackages = ["starship"],
                AutoWriteManagedProfile = true,
                SelectedBaselineRuleIds = [],
                MarkOnboardingCompleted = false,
            },
            ct);

        Assert.True(degradedRes.TryGetSuccess(out var degradedReport));
        Assert.True(degradedReport.Succeeded);
        Assert.True(degradedReport.CompletedWithDegradations);
        Assert.False(degradedReport.ManagedProfileWritten);
        Assert.False(degradedReport.UnifiedProxySynced);
        Assert.True(degradedReport.Warnings.Count >= 5);
    }

    [Fact]
    public async Task BootstrapOrchestratorDownloadScoopInstallerScriptHandlesHttpErrorsSizeCapAndProxyCredentials()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var destPath = Path.Combine(sandbox.RootDirectory, "downloaded.ps1");

        // 1. Valid 200 OK payload writes exact script bytes atomically.
        using var okHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Write-Output 'scoop'", Utf8NoBom),
            }));
        var okRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            okHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(okRes.IsSuccess);
        Assert.Equal("Write-Output 'scoop'", await File.ReadAllTextAsync(destPath, Utf8NoBom, ct));

        // 2. HTTP 500 -> NetworkError.
        using var errHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var errRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            errHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(errRes.TryGetFailure(out var httpFail));
        Assert.Equal(WinRackErrorCode.NetworkError, httpFail.Code);

        // 3. Empty body -> NetworkError.
        using var emptyHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([]),
            }));
        var emptyRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            emptyHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(emptyRes.TryGetFailure(out var emptyFail));
        Assert.Equal(WinRackErrorCode.NetworkError, emptyFail.Code);

        // 4. Oversized (> 512 KB) payload -> ValidationFailed.
        using var bigHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[(512 * 1024) + 16]),
            }));
        var bigRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            bigHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(bigRes.TryGetFailure(out var bigFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, bigFail.Code);

        // 5. HttpRequestException -> NetworkError; caller cancel -> Cancelled.
        using var netExHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused")));
        var netExRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            netExHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            ct);
        Assert.True(netExRes.TryGetFailure(out var netExFail));
        Assert.Equal(WinRackErrorCode.NetworkError, netExFail.Code);

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        using var slowHandler = new StubHttpMessageHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var cancelRes = await BootstrapOrchestrator.DownloadScoopInstallerScriptWithHandlerAsync(
            slowHandler,
            BootstrapOrchestrator.OfficialScoopInstallerUri,
            destPath,
            TimeSpan.FromSeconds(5),
            cancelledCts.Token);
        Assert.True(cancelRes.TryGetFailure(out var cancelFail));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelFail.Code);

        // 6. BuildWebProxy extracts user:pass, token-only, and handles null/empty.
        Assert.Null(BootstrapOrchestrator.BuildWebProxy(null));
        Assert.Null(BootstrapOrchestrator.BuildWebProxy(new Dictionary<string, string?>()));

        var credProxy = BootstrapOrchestrator.BuildWebProxy(new Dictionary<string, string?>
        {
            ["HTTPS_PROXY"] = "http://alice:p%40ss@127.0.0.1:7890",
        });
        Assert.NotNull(credProxy);
        var creds = Assert.IsType<NetworkCredential>(credProxy.Credentials);
        Assert.Equal("alice", creds.UserName);
        Assert.Equal("p@ss", creds.Password);

        var tokenProxy = BootstrapOrchestrator.BuildWebProxy(new Dictionary<string, string?>
        {
            ["HTTP_PROXY"] = "http://onlytoken@127.0.0.1:7890",
        });
        Assert.NotNull(tokenProxy);
        var tokenCreds = Assert.IsType<NetworkCredential>(tokenProxy.Credentials);
        Assert.Equal("onlytoken", tokenCreds.UserName);
        Assert.Equal(string.Empty, tokenCreds.Password);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class StubUserPathRegistrar : IUserPathRegistrar
    {
        public int EnsureCalls { get; private set; }
        public WinRackResult<UserPathMutationResult>? NextFailure { get; set; }

        public ValueTask<WinRackResult<bool>> IsRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(true));

        public ValueTask<WinRackResult<UserPathMutationResult>> EnsureRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
        {
            EnsureCalls++;
            return ValueTask.FromResult(NextFailure ?? WinRackResult.Ok(new UserPathMutationResult(true, @"C:\run", null, true)));
        }

        public ValueTask<WinRackResult<UserPathMutationResult>> RemoveRunDirectoryAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UserPathMutationResult(false, @"C:\run", null, true)));
    }

    private sealed class StubContextMenuRegistrar : IContextMenuRegistrar
    {
        public int RegisterCalls { get; private set; }
        public WinRackResult<ContextMenuMutationResult>? NextFailure { get; set; }

        public ValueTask<WinRackResult<bool>> IsRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(false));

        public ValueTask<WinRackResult<ContextMenuMutationResult>> RegisterAsync(
            string appExecutablePath,
            string? menuLabel = null,
            CancellationToken cancellationToken = default)
        {
            RegisterCalls++;
            return ValueTask.FromResult(NextFailure ?? WinRackResult.Ok(new ContextMenuMutationResult(true, null)));
        }

        public ValueTask<WinRackResult<ContextMenuMutationResult>> UnregisterAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new ContextMenuMutationResult(false, null)));
    }

    private sealed class StubTerminalInfraInspector : ITerminalInfraInspector
    {
        public IReadOnlyList<string> LastInstalledPackages { get; private set; } = [];
        public WinRackResult? NextKitFailure { get; set; }

        public ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new TerminalInfraSnapshot(
                true, @"C:\wt.exe", true, true, @"C:\pwsh.exe", "7.5.0", false, true, @"C:\winget.exe", [], new PowerShellEnvironmentSettings(false, false))));

        public ValueTask<WinRackResult<PowerShellEnvironmentSettings>> SetPowerShellEnvironmentSettingsAsync(
            PowerShellEnvironmentSettings settings,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(settings));

        public ValueTask<WinRackResult<ProcessExecutionResult>> BootstrapWithWinGetAsync(
            TerminalWinGetBootstrapTarget target,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5))));

        public ValueTask<WinRackResult> InstallKitPackagesAsync(
            IReadOnlyList<string> packageNames,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            LastInstalledPackages = [.. packageNames];
            return ValueTask.FromResult(NextKitFailure ?? WinRackResult.Ok());
        }
    }

    private sealed class FailingUnifiedProxyService : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxySnapshot>(WinRackErrorCode.GeneralError, "proxy read fail"));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(WinRackErrorCode.GeneralError, "proxy apply fail"));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> SaveAndSyncAsync(UnifiedProxySaveRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(WinRackErrorCode.GeneralError, "proxy save fail"));
    }

    private sealed class FailingProfileWriter : IManagedProfileWriter
    {
        public ValueTask<WinRackResult<ManagedProfileStatus>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ManagedProfileStatus>(WinRackErrorCode.GeneralError, "inspect fail"));

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteManagedBlockAsync(
            ProfileSnippetSelection selection,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ManagedProfileWriteResult>(WinRackErrorCode.GeneralError, "profile write fail"));

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> UpdateManagedComponentsAsync(
            ProfileSnippetPatch patch,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ManagedProfileWriteResult>(WinRackErrorCode.GeneralError, "profile write fail"));

        public ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ManagedProfileRemoveResult>(WinRackErrorCode.GeneralError, "remove fail"));
    }
}
