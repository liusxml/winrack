using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class OverviewAndGlobalSearchViewModelTests
{
    [Fact]
    public async Task OverviewViewModelAggregatesOfflineDomainsBuildsAttentionItemsAndDeepLinks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        // Bump seeded installed app 'ripgrep' catalog version to 14.2.0 and add cache bytes to exercise update & storage metrics.
        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);
        var cacheDir = Path.Combine(sandbox.ScoopUserRoot, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "ripgrep#14.1.0#pkg.zip"), new byte[2048], ct);

        // Register one healthy shortcut and one broken shortcut.
        var validExe = Path.Combine(sandbox.RootDirectory, "valid-tool.exe");
        await File.WriteAllTextAsync(validExe, string.Empty, ct);
        var addOk = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("validtool", ShortcutTargetKind.Executable, validExe),
            ct);
        Assert.True(addOk.IsSuccess);

        var brokenExe = Path.Combine(sandbox.RootDirectory, "will-delete.exe");
        await File.WriteAllTextAsync(brokenExe, string.Empty, ct);
        var addBroken = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("brokentool", ShortcutTargetKind.Executable, brokenExe),
            ct);
        Assert.True(addBroken.IsSuccess);
        File.Delete(brokenExe);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml")));

        var vfoxService = new StubOverviewVfoxService(
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true), new VfoxSdkVersionInfo("nodejs", "18.20.4", false)]),
            new VfoxInstalledSdk("java", null, [new VfoxSdkVersionInfo("java", "21.0.2", false)]),
        ]);

        var checkupEngine = new StubCheckupEngine
        {
            NextRunResult = WinRackResult.Ok(new CheckupReport(
                sandbox.TimeProvider.GetUtcNow(),
                new CheckupContext(
                    new ScoopRootResolution(sandbox.ScoopUserRoot, ScoopRootSource.EnvironmentVariable, true, sandbox.ScoopGlobalRoot, false),
                    new WinRackSettings(),
                    ScoopConfig: null,
                    InstalledApps: [],
                    Buckets: [],
                    WinRackDataDirectory: sandbox.DataHomeDirectory),
                [
                    new CheckupItemResult("baseline.aria2", CheckupRuleCategory.Baseline, "aria2", "ok", CheckupSeverity.Pass, false, false),
                    new CheckupItemResult("baseline.long-paths", CheckupRuleCategory.Baseline, "Long Paths", "warn", CheckupSeverity.Warning, true, true),
                ],
                [],
                PassCount: 1,
                WarningCount: 1,
                ErrorCount: 0,
                DismissedCount: 0)),
        };

        var conflictAnalyzer = new StubPathConflictAnalyzer(new PathConflictAnalysisReport(
            sandbox.TimeProvider.GetUtcNow(),
            [],
            [
                new PathShadowConflict(
                    "node",
                    new PathExecutableCandidate("node", @"C:\Program Files\nodejs\node.exe", @"C:\Program Files\nodejs", PathEntryOrigin.SystemOrUser, 0),
                    [new PathExecutableCandidate("node", @"C:\Users\u\.vfox\sdks\nodejs\node.exe", @"C:\Users\u\.vfox\sdks\nodejs", PathEntryOrigin.VfoxManaged, 1)],
                    InvolvesVfox: true,
                    InvolvesScoop: false,
                    InvolvesWinRackRun: false,
                    IsIgnoredByVfox: false,
                    Summary: "node.exe shadowed"),
            ],
            VfoxDoctorReport: null,
            VfoxDoctorIssues: [],
            VfoxUnavailableReason: null));

        var proxyService = new StubUnifiedProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop", "config.json"),
            ScoopProxyEnabled: true,
            ScoopProxyDisplay: "127.0.0.1:7890",
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml"),
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: false,
            EffectiveEndpointDisplay: "127.0.0.1:7890"));

        using var shell = new MainShellViewModel(
            navigation,
            localization,
            drawer,
            sandbox.SettingsStore,
            dispatcher,
            sandbox.WorkspaceStore);

        using var vm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);

        Assert.True(vm.ScoopDetected);
        Assert.True(vm.InstalledAppsCount >= 1);
        Assert.Equal(1, vm.UpdatableAppsCount);
        Assert.Equal(1, shell.AppsUpdateBadgeCount);
        Assert.True(vm.VfoxDetected);
        Assert.Equal("v1.1.0", vm.VfoxVersionDisplay);
        Assert.Equal(2, vm.InstalledSdksCount);
        Assert.Equal(3, vm.InstalledSdkVersionsCount);
        Assert.True(vm.HasActiveRuntimes);
        Assert.Equal(2, vm.ActiveRuntimes.Count);
        Assert.Equal(2, vm.ShortcutsCount);
        Assert.Equal(1, vm.HealthyShortcutsCount);
        Assert.Equal(1, vm.BrokenShortcutsCount);
        Assert.Equal(1, vm.CheckupPassedCount);
        Assert.Equal(2, vm.CheckupTotalCount);
        Assert.Equal(1, vm.PathConflictsCount);
        Assert.Equal(2, vm.HealthIssuesCount);
        Assert.False(vm.IsHealthy);
        Assert.True(vm.IsProxyEnabled);
        Assert.False(vm.IsProxyAligned);
        Assert.Equal("127.0.0.1:7890", vm.ProxyEndpointDisplay);
        Assert.True(vm.HasAttentionItems);

        // Verify attention items include proxy mismatch, checkup, PATH conflicts, broken shortcuts, and updates.
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Settings);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Sdks);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Run);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Apps);

        // Verify navigation commands emit expected typed deep-link payloads.
        vm.OpenProxySettingsCommand.Execute(null);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
        var settingsParam = Assert.IsType<SettingsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("proxy", settingsParam.FocusSection);

        vm.OpenAppsUpdatesCommand.Execute(null);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);
        var updatesParam = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(AppsSubTab.Installed, updatesParam.Tab);
        Assert.True(updatesParam.FilterUpdatesOnly);

        vm.OpenRuntimeChipCommand.Execute(vm.ActiveRuntimes[0]);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);
        var sdkParam = Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("nodejs", sdkParam.SelectedSdkName);

        vm.InvokeAttentionItemCommand.Execute(vm.AttentionItems[0]);
        Assert.Equal(vm.AttentionItems[0].TargetPage, navigation.CurrentPage);

        // Verify byte-size formatter across scales.
        Assert.Equal("512 B", OverviewViewModel.FormatByteSize(512));
        Assert.Equal("2.0 KB", OverviewViewModel.FormatByteSize(2048));
        Assert.Equal("1.5 MB", OverviewViewModel.FormatByteSize(1572864));
        Assert.Equal("1.00 GB", OverviewViewModel.FormatByteSize(1073741824));
    }

    [Fact]
    public async Task OverviewViewModelV2CockpitSwitchesGlobalSdksSyncsBucketsCoordinatesUpdatesAndBuildsPills()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        // Make 'ripgrep' (User) updatable and also add an updatable 'winrack' self-app (must be excluded from NormalUpdatableApps) + global updatable 'fd'.
        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(Path.Combine(mainBucket, "ripgrep.json"), """{"version":"14.2.0","description":"Fast regex search"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(mainBucket, "winrack.json"), """{"version":"1.2.0","description":"WinRack"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(mainBucket, "fd.json"), """{"version":"10.2.0","description":"Fast find"}""", ct);

        var wrCur = Path.Combine(sandbox.ScoopUserRoot, "apps", "winrack", "current");
        Directory.CreateDirectory(wrCur);
        await File.WriteAllTextAsync(Path.Combine(wrCur, "manifest.json"), """{"version":"1.1.0","description":"WinRack"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(wrCur, "install.json"), """{"bucket":"main","architecture":"64bit","hold":false}""", ct);

        var fdCur = Path.Combine(sandbox.ScoopGlobalRoot, "apps", "fd", "current");
        Directory.CreateDirectory(fdCur);
        await File.WriteAllTextAsync(Path.Combine(fdCur, "manifest.json"), """{"version":"10.1.0","description":"Fast find"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(fdCur, "install.json"), """{"bucket":"main","architecture":"64bit","hold":false}""", ct);

        // Seed vfox config.yaml with path.mode=baseline.
        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(vfoxHome);
        await File.WriteAllTextAsync(Path.Combine(vfoxHome, "config.yaml"), "path:\n  mode: baseline\n", ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var dialog = new FakeDialogService { NextConfirmationResult = true, NextCustomResult = true };
        var picker = new FakeFilePickerService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: vfoxHome,
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 1),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(vfoxHome, "config.yaml")));
        var vfoxRunner = new VfoxCommandRunner(vfoxResolver, sandbox.ProcessRunner, sandbox.LockManager, sandbox.SettingsStore, timeProvider: sandbox.TimeProvider, useFreshEnvironment: false);
        var vfoxConfigStore = new VfoxConfigStore(vfoxResolver, vfoxRunner, sandbox.LockManager, AtomicFileWriter.Default, sandbox.SettingsStore, sandbox.ChangeJournal, timeProvider: sandbox.TimeProvider);
        var vfoxService = new StubOverviewVfoxService(
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true), new VfoxSdkVersionInfo("nodejs", "18.20.4", false, IsLinkedExternal: true)]),
            new VfoxInstalledSdk("java", null, [new VfoxSdkVersionInfo("java", "21.0.2", false)]),
        ]);
        var tomlGenerator = new VfoxTomlGenerator(vfoxService, AtomicFileWriter.Default, sandbox.LockManager, sandbox.SettingsStore);

        var checkupEngine = new StubCheckupEngine
        {
            NextRunResult = WinRackResult.Ok(new CheckupReport(
                sandbox.TimeProvider.GetUtcNow(),
                new CheckupContext(
                    new ScoopRootResolution(sandbox.ScoopUserRoot, ScoopRootSource.EnvironmentVariable, true, sandbox.ScoopGlobalRoot, true),
                    new WinRackSettings(),
                    ScoopConfig: null,
                    InstalledApps: [],
                    Buckets: [],
                    WinRackDataDirectory: sandbox.DataHomeDirectory),
                [
                    new CheckupItemResult("baseline.aria2", CheckupRuleCategory.Baseline, "aria2", "ok", CheckupSeverity.Pass, false, false),
                    new CheckupItemResult("baseline.wt-default", CheckupRuleCategory.Baseline, "WT Default", "WT installed but not default.", CheckupSeverity.Info, RequiresElevation: false, CanAutoFix: false),
                    new CheckupItemResult("baseline.long-paths", CheckupRuleCategory.Baseline, "Long Paths", "NTFS LongPathsEnabled is disabled.", CheckupSeverity.Warning, RequiresElevation: true, CanAutoFix: true),
                    new CheckupItemResult("health.core-tools", CheckupRuleCategory.SystemHealth, "Core Tools", "Missing core tools: dark.", CheckupSeverity.Error, RequiresElevation: false, CanAutoFix: true),
                ],
                [],
                PassCount: 1,
                WarningCount: 2,
                ErrorCount: 1,
                DismissedCount: 0)),
        };

        var conflictAnalyzer = new StubPathConflictAnalyzer(new PathConflictAnalysisReport(
            sandbox.TimeProvider.GetUtcNow(),
            [],
            [
                new PathShadowConflict(
                    "node",
                    new PathExecutableCandidate("node", @"C:\Program Files\nodejs\node.exe", @"C:\Program Files\nodejs", PathEntryOrigin.SystemOrUser, 0),
                    [new PathExecutableCandidate("node", @"C:\Users\u\.vfox\sdks\nodejs\node.exe", @"C:\Users\u\.vfox\sdks\nodejs", PathEntryOrigin.VfoxManaged, 1)],
                    InvolvesVfox: true,
                    InvolvesScoop: false,
                    InvolvesWinRackRun: false,
                    IsIgnoredByVfox: false,
                    Summary: "node.exe shadowed"),
            ],
            VfoxDoctorReport: null,
            VfoxDoctorIssues: [],
            VfoxUnavailableReason: null));

        var proxyService = new StubUnifiedProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop", "config.json"),
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(vfoxHome, "config.yaml"),
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: true,
            EffectiveEndpointDisplay: null));

        var terminalInspector = new StubOverviewTerminalInspector(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: true,
            WindowsTerminalPath: @"C:\Apps\wt.exe",
            IsDefaultTerminalConfigured: true,
            PowerShell7Installed: true,
            PowerShell7Version: "7.6.11",
            PowerShell7Path: @"C:\Program Files\PowerShell\7\pwsh.exe",
            IsPowerShell7ScoopManaged: false,
            WinGetAvailable: true,
            WinGetPath: @"C:\Windows\System32\winget.exe",
            KitComponents: [],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false)));

        var updateCoordinator = new StubOverviewUpdateCoordinator();
        var userPathRegistrar = new StubOverviewUserPathRegistrar(registered: true);
        var elevated = false;

        using var vm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            terminalInfraInspector: terminalInspector,
            selfUpdateLauncher: null,
            dialogService: dialog,
            taskDrawer: drawer,
            appLifetimeService: null,
            scoopCommandExecutor: sandbox.ScoopCommandExecutor,
            updateCoordinator: updateCoordinator,
            userPathRegistrar: userPathRegistrar,
            vfoxConfigStore: vfoxConfigStore,
            tomlGenerator: tomlGenerator,
            filePickerService: picker,
            clipboardService: clipboard,
            isProcessElevated: () => elevated);

        await vm.LoadCommand.ExecuteAsync(null);

        // Top readiness strip & KPI metrics.
        Assert.True(vm.WtPillReady);
        Assert.Contains("Default", vm.WtPillText, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.PwshPillReady);
        Assert.Contains("v7.6.11", vm.PwshPillText, StringComparison.Ordinal);
        Assert.True(vm.ScoopPillReady);
        Assert.True(vm.VfoxPillReady);
        Assert.Contains("v1.1.1", vm.VfoxPillText, StringComparison.Ordinal);
        Assert.Equal("path.mode: baseline", vm.VfoxPathModeDisplay);
        Assert.Equal(1, vm.ActiveGlobalSdksCount);
        Assert.True(vm.IsRunPathRegistered);
        Assert.Equal(2, vm.PendingCheckupIssuesCount);
        Assert.Equal(3, vm.HealthIssuesCount);

        // Manual WinRack update is surfaced when detached self-update is unavailable, while excluded from bulk feed.
        Assert.False(vm.HasSelfUpdateAvailable);
        Assert.True(vm.HasManualWinRackUpdateAvailable);
        Assert.True(vm.HasAnyWinRackUpdateAvailable);
        Assert.Contains("scoop update winrack", vm.SelfUpdateSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, vm.UpdatableAppsCount);

        // Regular updatable apps exclude winrack self-app.
        Assert.Equal(2, vm.NormalUpdatableAppsCount);
        Assert.Contains(vm.NormalUpdatableApps, static a => a.Name == "ripgrep");
        Assert.Contains(vm.NormalUpdatableApps, static a => a.Name == "fd");
        Assert.DoesNotContain(vm.NormalUpdatableApps, static a => a.Name == "winrack");

        // Item-level health todos include PATH conflict and UAC-flagged baseline.
        Assert.Contains(vm.AttentionItems, static i => i.TargetPage == AppPageKey.Sdks && i.Title.Contains("node", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(vm.AttentionItems, static i => i.RequiresElevation && i.TargetPage == AppPageKey.Apps);

        // Smart KPI navigation jumps to updates filter and SDK diagnostics when active.
        vm.OpenSmartAppsCommand.Execute(null);
        Assert.True(Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter).FilterUpdatesOnly);
        vm.OpenSmartHealthCommand.Execute(null);
        Assert.Equal(SdksSubTab.Diagnostics, Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter).Tab);

        // WT snippet dialog opens cleanly.
        Assert.True(vm.CanOpenWtSnippet);
        await vm.OpenWtSnippetDialogCommand.ExecuteAsync(null);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is WtSettingsSnippetDialogViewModel);

        // Global SDK Quick Switcher options, switch, unset, export dialog & OpenSdkByName.
        Assert.Equal(2, vm.SdkQuickSwitchers.Count);
        var nodeTile = vm.SdkQuickSwitchers[0];
        Assert.True(nodeTile.HasActiveGlobal);
        Assert.Equal("v20.11.0", nodeTile.ActiveBadgeText);
        Assert.Equal("20.11.0", nodeTile.SelectedOption.VersionValue);
        Assert.Contains(nodeTile.VersionOptions, static o => o.DisplayLabel.Contains("(linked)", StringComparison.Ordinal));

        await vm.SwitchGlobalSdkVersionCommand.ExecuteAsync(new OverviewSdkSwitchRequest("nodejs", "18.20.4"));
        Assert.Equal(("nodejs", "18.20.4"), vfoxService.LastUsedGlobal);
        Assert.True(vm.HasStatusMessage);

        await vm.SwitchGlobalSdkVersionCommand.ExecuteAsync(new OverviewSdkSwitchRequest("nodejs", null));
        Assert.Equal("nodejs", vfoxService.LastUnusedGlobal);
        Assert.True(vm.HasStatusMessage);

        vm.OpenSdkByNameCommand.Execute("java");
        Assert.Equal("java", Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter).SelectedSdkName);

        Assert.True(vm.CanExportVfoxToml);
        var exportVm = vm.CreateExportTomlDialogViewModel();
        Assert.NotNull(exportVm);
        vm.ReportExportSuccess(new VfoxTomlGenerationResult(
            Path.Combine(sandbox.RootDirectory, ".vfox.toml"),
            VfoxTomlWriteMode.IncrementalMerge,
            false,
            new Dictionary<string, string> { ["nodejs"] = "20.11.0" },
            "[tools]\nnodejs = \"20.11.0\"\n"));
        Assert.True(vm.HasStatusMessage);

        // Sync buckets runs scoop update via TaskDrawer.
        await vm.SyncBucketsCommand.ExecuteAsync(null);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), static c => c.EndsWith("|update", StringComparison.Ordinal));

        // Update single global app when not elevated -> error banner without calling coordinator.
        var globalFd = vm.NormalUpdatableApps.Single(static a => a.Name == "fd");
        await vm.UpdateSingleAppCommand.ExecuteAsync(globalFd);
        Assert.True(vm.HasErrorBanner);

        // Update single user app -> executes via P1 coordinator.
        var userRg = vm.NormalUpdatableApps.Single(static a => a.Name == "ripgrep");
        await vm.UpdateSingleAppCommand.ExecuteAsync(userRg);
        Assert.Contains("ripgrep", updateCoordinator.LastIdleBatch);

        // Update all apps when not elevated prompts to update user-only; cancelling skips, confirming updates user apps.
        dialog.NextConfirmationResult = false;
        updateCoordinator.LastIdleBatch.Clear();
        await vm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Empty(updateCoordinator.LastIdleBatch);

        dialog.NextConfirmationResult = true;
        await vm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Contains("ripgrep", updateCoordinator.LastIdleBatch);

        // Occupied app triggers RunningAppsUpdateDialog.
        updateCoordinator.NextPlan = new AppUpdateBatchPlan(
            [],
            [new RunningAppOccupancy("ripgrep", false, [new RunningAppProcessMatch(1234, "rg.exe", @"C:\scoop\apps\ripgrep\current\rg.exe", true, false, false)], false, false)],
            false);
        await vm.UpdateSingleAppCommand.ExecuteAsync(userRg);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is RunningAppsUpdateDialogViewModel);

        // Elevated global update executes global app via ScoopCommandExecutor.
        elevated = true;
        updateCoordinator.NextPlan = null;
        await vm.UpdateSingleAppCommand.ExecuteAsync(globalFd);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), static c => c.Contains("update fd --global", StringComparison.Ordinal));

        // Second refresh preserves unchanged quick-switcher items without recreating them.
        var nodeTileBeforeRefresh = vm.SdkQuickSwitchers.Single(static t => t.SdkName == "nodejs");
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.SdkQuickSwitchers.Count);
        Assert.Same(nodeTileBeforeRefresh, vm.SdkQuickSwitchers.Single(static t => t.SdkName == "nodejs"));

        // Scoped occupancy: global ripgrep running must not block idle user ripgrep or show global in dialog.
        dialog.CustomDialogsShown.Clear();
        updateCoordinator.LastIdleBatch.Clear();
        updateCoordinator.NextPlan = new AppUpdateBatchPlan(
            [],
            [new RunningAppOccupancy("ripgrep", IsGlobalScope: true, [new RunningAppProcessMatch(5678, "rg.exe", @"C:\GlobalScoop\apps\ripgrep\current\rg.exe", true, false, false)], false, false)],
            false);
        await vm.UpdateSingleAppCommand.ExecuteAsync(userRg);
        Assert.Contains("ripgrep", updateCoordinator.LastIdleBatch);
        Assert.DoesNotContain(dialog.CustomDialogsShown, static d => d is RunningAppsUpdateDialogViewModel);

        // Partial idle batch failure preserves ErrorBanner across Overview reload and suppresses completion banner.
        updateCoordinator.NextPlan = null;
        updateCoordinator.NextIdleFailure = ("fd", new WinRackFailure(WinRackErrorCode.GeneralError, "Simulated fd update failure"));
        await vm.UpdateSingleAppCommand.ExecuteAsync(userRg);
        Assert.True(vm.HasErrorBanner);
        Assert.False(vm.HasStatusMessage);
        updateCoordinator.NextIdleFailure = null;

        // Failed SDK switch preserves ErrorBanner across reconciliation reload.
        vfoxService.NextUseFailure = new WinRackFailure(WinRackErrorCode.GeneralError, "Simulated vfox use failure");
        await vm.SwitchGlobalSdkVersionCommand.ExecuteAsync(new OverviewSdkSwitchRequest("nodejs", "18.20.4"));
        Assert.True(vm.HasErrorBanner);
        Assert.False(vm.HasStatusMessage);
        vfoxService.NextUseFailure = null;

        // Elevated Update All with both idle user and idle global installs of the same package updates both independently.
        var globalRgDir = Path.Combine(sandbox.ScoopGlobalRoot, "apps", "ripgrep", "14.0.0");
        Directory.CreateDirectory(globalRgDir);
        await File.WriteAllTextAsync(Path.Combine(globalRgDir, "install.json"), """{"bucket":"main","architecture":"64bit"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(globalRgDir, "manifest.json"), """{"version":"14.0.0","description":"ripgrep global"}""", ct);
        await vm.RefreshCommand.ExecuteAsync(null);
        elevated = true;
        updateCoordinator.LastIdleBatch.Clear();
        await vm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Contains("ripgrep", updateCoordinator.LastIdleBatch);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), static c => c.Contains("update ripgrep --global", StringComparison.Ordinal));

        // Exercise fallback update path (no coordinator), non-default WT / Scoop pwsh / missing tools pills, and Aggressive/Legacy path modes.
        await File.WriteAllTextAsync(Path.Combine(vfoxHome, "config.yaml"), "path:\n  mode: aggressive\n", ct);
        var fallbackTerminal = new StubOverviewTerminalInspector(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: true,
            WindowsTerminalPath: @"C:\Apps\wt.exe",
            IsDefaultTerminalConfigured: false,
            PowerShell7Installed: true,
            PowerShell7Version: "7.6.11",
            PowerShell7Path: @"C:\Scoop\apps\pwsh\current\pwsh.exe",
            IsPowerShell7ScoopManaged: true,
            WinGetAvailable: false,
            WinGetPath: null,
            KitComponents: [],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false)));
        using var fallbackVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            new StubPathConflictAnalyzer(new PathConflictAnalysisReport(sandbox.TimeProvider.GetUtcNow(), [], [], null, [], null)),
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            terminalInfraInspector: fallbackTerminal,
            dialogService: dialog,
            taskDrawer: drawer,
            scoopCommandExecutor: sandbox.ScoopCommandExecutor,
            userPathRegistrar: new StubOverviewUserPathRegistrar(registered: false),
            vfoxConfigStore: vfoxConfigStore,
            isProcessElevated: () => false);

        await fallbackVm.LoadCommand.ExecuteAsync(null);
        Assert.True(fallbackVm.WtPillReady);
        Assert.Contains("Scoop", fallbackVm.PwshPillText, StringComparison.Ordinal);
        Assert.Equal("path.mode: aggressive", fallbackVm.VfoxPathModeDisplay);
        Assert.False(fallbackVm.IsRunPathRegistered);
        fallbackVm.OpenSmartHealthCommand.Execute(null);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);

        // Fallback single-app update without coordinator uses ScoopCommandExecutor directly.
        var fallbackRg = fallbackVm.NormalUpdatableApps.Single(static a => a.Name == "ripgrep" && a.Scope == ScoopScope.User);
        await fallbackVm.UpdateSingleAppCommand.ExecuteAsync(fallbackRg);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), static c => c.Contains("update ripgrep", StringComparison.Ordinal));

        // Direct SDK switch without TaskDrawer and missing terminal tools pills.
        await File.WriteAllTextAsync(Path.Combine(vfoxHome, "config.yaml"), "path:\n  mode: legacy\n", ct);
        var missingTerminal = new StubOverviewTerminalInspector(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: false,
            WindowsTerminalPath: null,
            IsDefaultTerminalConfigured: false,
            PowerShell7Installed: false,
            PowerShell7Version: null,
            PowerShell7Path: null,
            IsPowerShell7ScoopManaged: false,
            WinGetAvailable: false,
            WinGetPath: null,
            KitComponents: [],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false)));
        using var directVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            terminalInfraInspector: missingTerminal,
            vfoxConfigStore: vfoxConfigStore);

        await directVm.LoadCommand.ExecuteAsync(null);
        Assert.True(directVm.HasTerminalStatus);
        Assert.False(directVm.WtPillReady);
        Assert.True(directVm.WtPillMissing);
        Assert.False(directVm.WtPillUnavailable);
        Assert.False(directVm.PwshPillReady);
        Assert.True(directVm.PwshPillMissing);
        Assert.Equal("path.mode: legacy", directVm.VfoxPathModeDisplay);
        Assert.Contains(directVm.AttentionItems, static a => a.TargetPage == AppPageKey.Terminal);
        await directVm.SwitchGlobalSdkVersionCommand.ExecuteAsync(new OverviewSdkSwitchRequest("nodejs", "20.11.0"));
        Assert.True(directVm.HasStatusMessage);

        // Terminal probe failure surfaces an unavailable pill rather than falsely claiming tools are missing.
        using var unavailableTermVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            terminalInfraInspector: new FailingOverviewTerminalInspector());
        await unavailableTermVm.LoadCommand.ExecuteAsync(null);
        Assert.False(unavailableTermVm.HasTerminalStatus);
        Assert.False(unavailableTermVm.WtPillReady);
        Assert.False(unavailableTermVm.WtPillMissing);
        Assert.True(unavailableTermVm.WtPillUnavailable);
        Assert.Contains("Unavailable", unavailableTermVm.WtPillText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Unavailable", unavailableTermVm.PwshPillText, StringComparison.OrdinalIgnoreCase);

        // Executor-only batch partial progress refreshes Overview while preserving the failed app's error.
        var partialExecutor = new SequenceScoopCommandExecutor([0, 1]);
        using var partialFallbackVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            dialogService: dialog,
            taskDrawer: drawer,
            scoopCommandExecutor: partialExecutor,
            isProcessElevated: () => true);
        await partialFallbackVm.LoadCommand.ExecuteAsync(null);
        await partialFallbackVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.True(partialFallbackVm.HasErrorBanner);
        Assert.False(partialFallbackVm.HasStatusMessage);
        Assert.Equal(2, partialExecutor.Invocations.Count);

        // Bucket sync succeeds but post-sync settings reload fails -> stale-catalog error shown and no false success status.
        var settingsFilePath = sandbox.PathProvider.SettingsFilePath;
        using var staleSyncVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            taskDrawer: drawer,
            scoopCommandExecutor: new SequenceScoopCommandExecutor(
                [0],
                onExecute: () => File.WriteAllText(settingsFilePath, """{"schemaVersion":999}""")));
        await staleSyncVm.LoadCommand.ExecuteAsync(null);
        await staleSyncVm.SyncBucketsCommand.ExecuteAsync(null);
        Assert.True(staleSyncVm.HasErrorBanner);
        Assert.False(staleSyncVm.HasStatusMessage);
        Assert.Contains("stale", staleSyncVm.ErrorBanner ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GlobalSearchViewModelFiltersOfflineSourcesExecutesActionsAndResolvesFromDi()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "fd.json"),
            """{"version":"10.2.0","description":"Simple, fast and user-friendly alternative to find"}""",
            ct);

        var exePath = Path.Combine(sandbox.RootDirectory, "editor.exe");
        await File.WriteAllTextAsync(exePath, string.Empty, ct);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("ed", ShortcutTargetKind.Executable, exePath),
            ct)).IsSuccess);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml")));

        var vfoxService = new StubOverviewVfoxService(
        [
            new VfoxInstalledSdk("python", "3.12.4", [new VfoxSdkVersionInfo("python", "3.12.4", true)]),
        ]);

        var vm = new GlobalSearchViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            sandbox.SettingsStore,
            navigation,
            drawer,
            localizer,
            dispatcher);

        await vm.PrepareAsync(ct);

        // Empty query shows built-in quick navigation commands.
        Assert.True(vm.HasResults);
        Assert.All(vm.Results, static r => Assert.Equal(GlobalSearchCategory.Command, r.Category));

        // Search installed Scoop app ('ripgrep' seeded by sandbox).
        vm.Query = "ripgrep";
        var installedMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.InstalledApp && r.Title == "ripgrep");
        Assert.DoesNotContain(vm.Results, static r => r.Category == GlobalSearchCategory.CatalogPackage && r.Title == "ripgrep");
        vm.ExecuteResultCommand.Execute(installedMatch);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);
        var installedNav = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("ripgrep", installedNav.SelectedPackageName);

        // Search offline cached catalog package (not installed).
        vm.Query = "fd";
        var catalogMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.CatalogPackage && r.Title == "fd");
        vm.ExecuteResultCommand.Execute(catalogMatch);
        var exploreNav = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(AppsSubTab.Explore, exploreNav.Tab);
        Assert.Equal("fd", exploreNav.SelectedPackageName);

        // Search installed SDK.
        vm.Query = "python";
        var sdkMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Sdk && r.Title == "python");
        vm.ExecuteResultCommand.Execute(sdkMatch);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);

        // Search Win+R shortcut.
        vm.Query = "ed";
        var shortcutMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Shortcut && r.Title == "ed");
        vm.ExecuteResultCommand.Execute(shortcutMatch);
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);

        // Search "Terminal" prioritizes Terminal Tools ahead of onboarding description matches.
        vm.Query = "Terminal";
        Assert.NotEmpty(vm.Results);
        Assert.Equal(AppPageKey.Terminal, vm.Results[0].TargetPage);

        // Execute Onboarding quick command -> navigates in non-full-screen rerun mode.
        vm.Query = "Setup";
        var onboardingCmd = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Command && r.TargetPage == AppPageKey.Onboarding);
        vm.ExecuteResultCommand.Execute(onboardingCmd);
        Assert.Equal(AppPageKey.Onboarding, navigation.CurrentPage);
        var onboardingParam = Assert.IsType<OnboardingNavigationRequest>(navigation.CurrentParameter);
        Assert.False(onboardingParam.IsFullScreenColdStart);

        // Execute Toggle Console quick command.
        vm.Query = "Console";
        var consoleCmd = Assert.Single(vm.Results, static r => r.ToggleTaskDrawer);
        vm.ExecuteResultCommand.Execute(consoleCmd);
        Assert.True(drawer.IsVisible);
        Assert.True(drawer.IsExpanded);

        // Verify DI registration resolves OverviewViewModel, GlobalSearchViewModel, and MainShellViewModel cleanly.
        var services = new ServiceCollection();
        services
            .AddWinRackCoreFoundation(ProcessRole.Gui)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration()
            .AddWinRackPresentation();
        services.AddSingleton<ILocalizationService>(localization);
        services.AddSingleton<INavigationService>(navigation);
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IUiDispatcher>(dispatcher);
        services.AddSingleton<IClipboardService>(clipboard);
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IShellLauncher>(new FakeShellLauncher());

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<OverviewViewModel>());
        Assert.NotNull(provider.GetRequiredService<GlobalSearchViewModel>());
        Assert.NotNull(provider.GetRequiredService<MainShellViewModel>());
    }

    [Fact]
    public async Task OverviewViewModelOnlyFallsBackToScoopVfoxVersionWhenResolvedExecutableIsScoopManaged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var vfoxAppDir = Path.Combine(sandbox.ScoopUserRoot, "apps", "vfox", "1.1.1");
        var vfoxCurrent = Path.Combine(sandbox.ScoopUserRoot, "apps", "vfox", "current");
        Directory.CreateDirectory(vfoxAppDir);
        Directory.CreateDirectory(vfoxCurrent);
        await File.WriteAllTextAsync(Path.Combine(vfoxCurrent, "manifest.json"), """{"version":"1.1.1","description":"vfox"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(vfoxCurrent, "install.json"), """{"bucket":"main","architecture":"64bit"}""", ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var navigation = new FakeNavigationService();
        var checkupEngine = new StubCheckupEngine();
        var conflictAnalyzer = new StubPathConflictAnalyzer(new PathConflictAnalysisReport(
            sandbox.TimeProvider.GetUtcNow(),
            [],
            [],
            VfoxDoctorReport: null,
            VfoxDoctorIssues: [],
            VfoxUnavailableReason: null));
        var proxyService = new StubUnifiedProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop", "config.json"),
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml"),
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: true,
            EffectiveEndpointDisplay: null));

        var customVfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.RootDirectory, "custom-vfox"),
            HomeSource: VfoxHomeSource.CustomSettings,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: Path.Combine(sandbox.RootDirectory, "custom-vfox", "vfox.exe"),
            ExecutableSource: VfoxExecutableSource.CustomVfoxHome,
            Version: null,
            IsVersionSupported: false,
            IsScoopManaged: false,
            ConfigFilePath: Path.Combine(sandbox.RootDirectory, "custom-vfox", "config.yaml")));
        var scoopVfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: Path.Combine(sandbox.ScoopUserRoot, "apps", "vfox", "current", "vfox.exe"),
            ExecutableSource: VfoxExecutableSource.ScoopCurrent,
            Version: null,
            IsVersionSupported: false,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml")));

        var vfoxService = new StubOverviewVfoxService([]);
        using var customVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            customVfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher);
        await customVm.LoadCommand.ExecuteAsync(null);
        Assert.DoesNotContain("1.1.1", customVm.VfoxVersionDisplay, StringComparison.Ordinal);

        using var scoopVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            scoopVfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher);
        await scoopVm.LoadCommand.ExecuteAsync(null);
        Assert.Equal("v1.1.1", scoopVm.VfoxVersionDisplay);
    }

    private sealed class StubVfoxPathResolver(VfoxEnvironmentInfo env) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(env);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));
    }

    private sealed class StubOverviewVfoxService(IReadOnlyList<VfoxInstalledSdk> sdks) : IVfoxService
    {
        public (string SdkName, string Version)? LastUsedGlobal { get; private set; }

        public string? LastUnusedGlobal { get; private set; }

        public WinRackFailure? NextUseFailure { get; set; }

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<VfoxEnvironmentInfo>(WinRackErrorCode.GeneralError));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(sdks));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(string pluginName, string? sourceUrl = null, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall = false, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastUsedGlobal = (sdkName, version);
            if (NextUseFailure is { } failure)
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(failure.Code, failure.Detail, failure.Parameters));
            }

            return ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty, EnvironmentBroadcastSucceeded: true)));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(string sdkName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastUnusedGlobal = sdkName;
            return ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
        }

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
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxDoctorReport(true, [], string.Empty, true)));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }

    private sealed class StubPathConflictAnalyzer(PathConflictAnalysisReport report) : IPathConflictAnalyzer
    {
        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeWithSettingsAsync(WinRackSettings? settings, IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));
    }

    private sealed class StubUnifiedProxyService(UnifiedProxySnapshot snapshot) : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(snapshot, false, false, null, null)));
    }

    private sealed class StubOverviewTerminalInspector(TerminalInfraSnapshot snapshot) : ITerminalInfraInspector
    {
        public ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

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
            => ValueTask.FromResult(WinRackResult.Ok());
    }

    private sealed class StubOverviewUserPathRegistrar(bool registered) : IUserPathRegistrar
    {
        public ValueTask<WinRackResult<bool>> IsRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(registered));

        public ValueTask<WinRackResult<UserPathMutationResult>> EnsureRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UserPathMutationResult(false, string.Empty, null, true)));

        public ValueTask<WinRackResult<UserPathMutationResult>> RemoveRunDirectoryAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UserPathMutationResult(false, string.Empty, null, true)));
    }

    private sealed class StubOverviewUpdateCoordinator : IAppUpdateCoordinator
    {
        public List<string> LastIdleBatch { get; } = [];

        public AppUpdateBatchPlan? NextPlan { get; set; }

        public (string AppName, WinRackFailure Failure)? NextIdleFailure { get; set; }

        public ValueTask<WinRackResult<AppUpdateBatchPlan>> AnalyzeUpdateBatchAsync(
            IReadOnlyList<string> targetAppNames,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(
                NextPlan ?? new AppUpdateBatchPlan(targetAppNames, [], false)));

        public ValueTask<WinRackResult<IdleBatchUpdateResult>> ExecuteIdleUpdatesAsync(
            IReadOnlyList<string> idleApps,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            LastIdleBatch.Clear();
            LastIdleBatch.AddRange(idleApps);
            var failed = new Dictionary<string, WinRackFailure>(StringComparer.OrdinalIgnoreCase);
            if (NextIdleFailure is { } nextFail)
            {
                failed[nextFail.AppName] = nextFail.Failure;
            }

            return ValueTask.FromResult(WinRackResult.Ok(
                new IdleBatchUpdateResult(idleApps, failed)));
        }

        public ValueTask<WinRackResult<OccupiedAppUpdateResult>> CoordinateOccupiedAppUpdateAsync(
            OccupiedAppUpdateRequest request,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(
                new OccupiedAppUpdateResult(request.AppName, true, 1, 0, [])));
    }

    private sealed class FailingOverviewTerminalInspector : ITerminalInfraInspector
    {
        public ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<TerminalInfraSnapshot>(WinRackErrorCode.GeneralError, "Probe failed"));

        public ValueTask<WinRackResult<PowerShellEnvironmentSettings>> SetPowerShellEnvironmentSettingsAsync(
            PowerShellEnvironmentSettings settings,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(settings));

        public ValueTask<WinRackResult<ProcessExecutionResult>> BootstrapWithWinGetAsync(
            TerminalWinGetBootstrapTarget target,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.GeneralError));

        public ValueTask<WinRackResult> InstallKitPackagesAsync(
            IReadOnlyList<string> packageNames,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail(WinRackErrorCode.GeneralError));
    }

    private sealed class SequenceScoopCommandExecutor(IReadOnlyList<int> exitCodes, Action? onExecute = null) : IScoopCommandExecutor
    {
        private int _index;

        public List<IReadOnlyList<string>> Invocations { get; } = [];

        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(scoopArguments);
            onExecute?.Invoke();
            var code = _index < exitCodes.Count ? exitCodes[_index++] : 0;
            return ValueTask.FromResult(WinRackResult.Ok(
                new ScoopCommandExecutionResult(
                    code,
                    string.Empty,
                    code == 0 ? string.Empty : "Simulated failure",
                    TimeSpan.FromMilliseconds(5))));
        }
    }
}
