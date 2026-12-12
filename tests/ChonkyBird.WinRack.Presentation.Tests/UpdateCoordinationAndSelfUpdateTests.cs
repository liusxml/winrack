using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class UpdateCoordinationAndSelfUpdateTests
{
    [Fact]
    public async Task RunningAppsUpdateDialogViewModelHandlesGracefulTimeoutForceKillSkipAndProtectedProcesses()
    {
        var ct = TestContext.Current.CancellationToken;
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();

        var fakeScoopApps = Path.Combine(Path.GetTempPath(), "winrack-test-scoop", "apps");
        var fakeGlobalApps = Path.Combine(Path.GetTempPath(), "winrack-test-global", "apps");

        var editorOcc = new RunningAppOccupancy(
            AppName: "vscode",
            IsGlobalScope: false,
            Processes:
            [
                new RunningAppProcessMatch(101, "Code.exe", Path.Combine(fakeScoopApps, "vscode", "1.90", "Code.exe"), true, false, false),
                new RunningAppProcessMatch(102, "Code.exe", Path.Combine(fakeScoopApps, "vscode", "1.90", "Code.exe"), false, false, false),
            ],
            HasElevatedOrInaccessible: false,
            HasInteractiveShellOrTerminal: false);

        var shellOcc = new RunningAppOccupancy(
            AppName: "pwsh",
            IsGlobalScope: false,
            Processes:
            [
                new RunningAppProcessMatch(201, "pwsh.exe", Path.Combine(fakeScoopApps, "pwsh", "7.5", "pwsh.exe"), true, false, true),
            ],
            HasElevatedOrInaccessible: false,
            HasInteractiveShellOrTerminal: true);

        var elevatedOcc = new RunningAppOccupancy(
            AppName: "sysmon",
            IsGlobalScope: true,
            Processes:
            [
                new RunningAppProcessMatch(301, "sysmon.exe", Path.Combine(fakeGlobalApps, "sysmon", "1.0", "sysmon.exe"), false, true, false),
            ],
            HasElevatedOrInaccessible: true,
            HasInteractiveShellOrTerminal: false);

        var editorItem = new OccupiedAppUpdateItemViewModel(editorOcc, "1.90.0", "1.91.0", localization);
        var shellItem = new OccupiedAppUpdateItemViewModel(shellOcc, "7.5.0", null, localization);
        var elevatedItem = new OccupiedAppUpdateItemViewModel(elevatedOcc, null, null, localization);

        Assert.Equal("1.90.0 → 1.91.0", editorItem.VersionTransition);
        Assert.Equal("Code.exe (PID 101) +1", editorItem.ProcessesSummary);
        Assert.True(editorItem.CanAutoClose);
        Assert.False(editorItem.RequiresManualClose);
        Assert.Null(editorItem.ManualCloseGuidance);
        Assert.True(editorItem.RelaunchAfterUpdate);

        Assert.Equal("7.5.0", shellItem.VersionTransition);
        Assert.Equal("pwsh.exe (PID 201)", shellItem.ProcessesSummary);
        Assert.False(shellItem.CanAutoClose);
        Assert.True(shellItem.RequiresManualClose);
        Assert.False(string.IsNullOrWhiteSpace(shellItem.ManualCloseGuidance));

        Assert.Equal(string.Empty, elevatedItem.VersionTransition);
        Assert.False(elevatedItem.CanAutoClose);
        Assert.True(elevatedItem.RequiresManualClose);
        Assert.False(string.IsNullOrWhiteSpace(elevatedItem.ManualCloseGuidance));

        var coordinator = new StubAppUpdateCoordinator();
        var vm = new RunningAppsUpdateDialogViewModel(
            coordinator,
            ["ripgrep", "fd"],
            [editorItem, shellItem, elevatedItem],
            containsWinRackSelf: true,
            localizer,
            dispatcher);

        Assert.True(vm.HasSafeUpdatedApps);
        Assert.True(vm.ContainsWinRackSelf);
        Assert.False(vm.AnyAppUpdated);

        // Dialog-wide busy state propagates to every occupied row so sibling action controls disable visually.
        Assert.True(editorItem.IsGracefulUpdateActionEnabled);
        Assert.True(editorItem.IsSkipActionEnabled);
        Assert.True(editorItem.IsRelaunchOptionEnabled);
        Assert.True(shellItem.IsSkipActionEnabled);

        vm.IsBusy = true;
        Assert.True(editorItem.IsDialogBusy);
        Assert.True(shellItem.IsDialogBusy);
        Assert.False(editorItem.IsGracefulUpdateActionEnabled);
        Assert.False(editorItem.IsSkipActionEnabled);
        Assert.False(editorItem.IsRelaunchOptionEnabled);
        Assert.False(shellItem.IsSkipActionEnabled);

        vm.IsBusy = false;
        Assert.False(editorItem.IsDialogBusy);
        Assert.False(shellItem.IsDialogBusy);
        Assert.True(editorItem.IsGracefulUpdateActionEnabled);
        Assert.True(shellItem.IsSkipActionEnabled);

        // 1. First graceful close attempt times out with remaining PID -> AwaitingForceKillConfirmation.
        coordinator.NextCoordinateOutcome = WinRackResult.Ok(new OccupiedAppUpdateResult(
            "vscode",
            UpdateSucceeded: false,
            ClosedGracefullyCount: 0,
            ForceTerminatedCount: 0,
            RemainingBlockingProcessIds: [101],
            Failure: new WinRackFailure(WinRackErrorCode.LockBusy, "Still open")));

        await vm.GracefulCloseAndUpdateCommand.ExecuteAsync(editorItem);
        Assert.Equal(OccupiedAppUpdateStage.AwaitingForceKillConfirmation, editorItem.Stage);
        Assert.True(editorItem.IsAwaitingForceKill);
        Assert.True(editorItem.CanConfirmForceKill);
        Assert.False(editorItem.CanStartGracefulUpdate);
        Assert.False(vm.AnyAppUpdated);

        // 2. Explicit secondary-confirmed force termination succeeds and relaunches.
        coordinator.NextCoordinateOutcome = WinRackResult.Ok(new OccupiedAppUpdateResult(
            "vscode",
            UpdateSucceeded: true,
            ClosedGracefullyCount: 0,
            ForceTerminatedCount: 2,
            RemainingBlockingProcessIds: [],
            RelaunchedExecutablePath: Path.Combine(fakeScoopApps, "vscode", "current", "Code.exe"),
            RelaunchedProcessId: 999));

        await vm.ForceTerminateAndUpdateCommand.ExecuteAsync(editorItem);
        Assert.Equal(OccupiedAppUpdateStage.Succeeded, editorItem.Stage);
        Assert.True(editorItem.IsSucceeded);
        Assert.True(vm.AnyAppUpdated);
        Assert.Equal(2, coordinator.CoordinateRequests.Count);
        Assert.True(coordinator.CoordinateRequests[0].AllowGracefulClose);
        Assert.False(coordinator.CoordinateRequests[0].AllowForceKillAfterGracefulTimeout);
        Assert.False(coordinator.CoordinateRequests[1].AllowGracefulClose);
        Assert.True(coordinator.CoordinateRequests[1].AllowForceKillAfterGracefulTimeout);

        // 3. Skip protected shell item cleanly.
        vm.SkipItemCommand.Execute(shellItem);
        Assert.Equal(OccupiedAppUpdateStage.Skipped, shellItem.Stage);
        Assert.True(shellItem.IsSkipped);
        Assert.False(shellItem.CanSkip);

        // 4. Unexpected coordinator failure marks item Failed and populates ErrorBanner.
        var failOcc = new RunningAppOccupancy(
            "notepadplusplus",
            false,
            [new RunningAppProcessMatch(401, "notepad++.exe", Path.Combine(fakeScoopApps, "notepadplusplus", "8", "notepad++.exe"), true, false, false)],
            false,
            false);
        var failItem = new OccupiedAppUpdateItemViewModel(failOcc, "8.6", "8.7", localization);
        vm.Items.Add(failItem);
        coordinator.NextCoordinateOutcome = WinRackResult.Fail<OccupiedAppUpdateResult>(
            WinRackErrorCode.GeneralError,
            "Coordinator failed");

        await vm.GracefulCloseAndUpdateCommand.ExecuteAsync(failItem);
        Assert.Equal(OccupiedAppUpdateStage.Failed, failItem.Stage);
        Assert.True(failItem.IsFailed);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorBanner));

        // 5. Retry after failure without relaunch succeeds cleanly.
        failItem.RelaunchAfterUpdate = false;
        coordinator.NextCoordinateOutcome = WinRackResult.Ok(new OccupiedAppUpdateResult(
            "notepadplusplus",
            UpdateSucceeded: true,
            ClosedGracefullyCount: 1,
            ForceTerminatedCount: 0,
            RemainingBlockingProcessIds: []));

        await vm.GracefulCloseAndUpdateCommand.ExecuteAsync(failItem);
        Assert.Equal(OccupiedAppUpdateStage.Succeeded, failItem.Stage);
        Assert.Null(vm.ErrorBanner);
        Assert.False(ct.IsCancellationRequested);
    }

    [Fact]
    public void SelfUpdateDialogViewModelFormatsVersionsClampsTimeoutAndGuardsBlockingTasks()
    {
        var blockedVm = new SelfUpdateDialogViewModel(
            currentVersion: "1.0.0",
            latestVersion: "1.2.0",
            relaunchExecutablePath: Path.Combine(Path.GetTempPath(), "apps", "winrack", "current", "WinRack.App.exe"),
            isGlobalScope: true,
            hasActiveBlockingTasks: true,
            waitForParentTimeoutSeconds: 1);

        Assert.Equal("v1.0.0 → v1.2.0", blockedVm.VersionTransitionDisplay);
        Assert.Equal(3, blockedVm.WaitForParentTimeoutSeconds);
        Assert.True(blockedVm.IsGlobalScope);
        Assert.True(blockedVm.HasActiveBlockingTasks);
        Assert.False(blockedVm.CanConfirmSelfUpdate);
        Assert.True(blockedVm.RelaunchAfterUpdate);

        var openVm = new SelfUpdateDialogViewModel(
            currentVersion: "1.0.0",
            latestVersion: null,
            relaunchExecutablePath: Path.Combine(Path.GetTempPath(), "apps", "winrack", "current", "WinRack.App.exe"),
            isGlobalScope: false,
            hasActiveBlockingTasks: false,
            waitForParentTimeoutSeconds: 120);

        Assert.Equal("v1.0.0", openVm.VersionTransitionDisplay);
        Assert.Equal(60, openVm.WaitForParentTimeoutSeconds);
        Assert.True(openVm.CanConfirmSelfUpdate);
        openVm.RelaunchAfterUpdate = false;
        Assert.False(openVm.RelaunchAfterUpdate);
    }

    [Fact]
    public async Task AppsInstalledViewModelCoordinatesSingleAppOccupiedSelfUpdateAndBulkPartitionedUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);

        // Seed Scoop-managed updatable 'vscode' and 'winrack' apps in user root.
        await SeedScoopAppAsync(sandbox.ScoopUserRoot, mainBucket, "vscode", "1.90.0", "1.91.0", ct);
        await SeedScoopAppAsync(sandbox.ScoopUserRoot, mainBucket, "winrack", "1.0.0", "1.1.0", ct);

        var relaunchPath = Path.Combine(sandbox.ScoopUserRoot, "apps", "winrack", "current", "WinRack.App.exe");
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var shellLauncher = new FakeShellLauncher();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var lifetime = new FakeAppLifetimeService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var coordinator = new StubAppUpdateCoordinator();
        var selfUpdateLauncher = new StubDetachedSelfUpdateLauncher(
            new DetachedSelfUpdateEligibility(true, false, Path.Combine(sandbox.ScoopUserRoot, "apps", "scoop", "current", "bin", "scoop.ps1"), relaunchPath));

        using var vm = new AppsInstalledViewModel(
            sandbox.WorkspaceStore,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            static () => false,
            sandbox.ShortcutCatalogService,
            navigation,
            coordinator,
            selfUpdateLauncher,
            lifetime);

        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.UpdatableAppsCount);

        // Selecting winrack exposes P2 self-update eligibility flag.
        var winRackApp = Assert.Single(vm.FilteredApps, static a => a.Name == "winrack");
        vm.SelectedApp = winRackApp;
        Assert.True(vm.IsSelectedAppSelfUpdateEligible);

        // Single-app winrack update routes to P2 SelfUpdateDialog and triggers graceful exit on confirmation.
        dialog.CustomDialogHandler = (modalVm, _) =>
        {
            var selfVm = Assert.IsType<SelfUpdateDialogViewModel>(modalVm);
            Assert.Equal("v1.0.0 → v1.1.0", selfVm.VersionTransitionDisplay);
            return Task.FromResult<object?>(true);
        };

        await vm.UpdateAppCommand.ExecuteAsync(winRackApp);
        Assert.Single(selfUpdateLauncher.LaunchCalls);
        Assert.Equal(1, lifetime.GracefulExitForSelfUpdateCount);

        // Single-app occupied update routes to P1 RunningAppsUpdateDialog.
        var vscodeApp = Assert.Single(vm.FilteredApps, static a => a.Name == "vscode");
        var vscodeOcc = new RunningAppOccupancy(
            "vscode",
            false,
            [new RunningAppProcessMatch(777, "Code.exe", Path.Combine(sandbox.ScoopUserRoot, "apps", "vscode", "1.90.0", "Code.exe"), true, false, false)],
            false,
            false);
        coordinator.NextBatchPlan = WinRackResult.Ok(new AppUpdateBatchPlan([], [vscodeOcc], false));
        coordinator.NextCoordinateOutcome = WinRackResult.Ok(new OccupiedAppUpdateResult("vscode", true, 1, 0, []));
        dialog.CustomDialogHandler = async (modalVm, _) =>
        {
            var runningVm = Assert.IsType<RunningAppsUpdateDialogViewModel>(modalVm);
            await runningVm.GracefulCloseAndUpdateCommand.ExecuteAsync(runningVm.Items[0]);
            return runningVm.AnyAppUpdated;
        };

        await vm.UpdateAppCommand.ExecuteAsync(vscodeApp);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is RunningAppsUpdateDialogViewModel);
        Assert.Single(coordinator.CoordinateRequests);

        // Single-app unoccupied update executes normal scoop update.
        var ripgrepApp = Assert.Single(vm.FilteredApps, static a => a.Name == "ripgrep");
        coordinator.NextBatchPlan = WinRackResult.Ok(new AppUpdateBatchPlan(["ripgrep"], [], false));
        await vm.UpdateAppCommand.ExecuteAsync(ripgrepApp);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|update ripgrep");

        // Bulk Update All splits idle (ripgrep) -> ExecuteIdleUpdatesAsync, occupied (vscode) -> P1 dialog, winrack -> P2 dialog.
        coordinator.NextBatchPlan = WinRackResult.Ok(new AppUpdateBatchPlan(["ripgrep"], [vscodeOcc], ContainsWinRackSelf: true));
        coordinator.NextIdleResult = WinRackResult.Ok(new IdleBatchUpdateResult(["ripgrep"], new Dictionary<string, WinRackFailure>()));
        dialog.CustomDialogsShown.Clear();
        dialog.CustomDialogHandler = (modalVm, _) =>
        {
            if (modalVm is RunningAppsUpdateDialogViewModel runningVm)
            {
                Assert.Contains("ripgrep", runningVm.SafeUpdatedApps);
                Assert.True(runningVm.ContainsWinRackSelf);
                return Task.FromResult<object?>(false);
            }

            if (modalVm is SelfUpdateDialogViewModel selfVm)
            {
                Assert.Equal("1.1.0", selfVm.LatestVersion);
                return Task.FromResult<object?>(true);
            }

            return Task.FromResult<object?>(false);
        };

        await vm.UpdateAllAppsCommand.ExecuteAsync(null);
        var idleBatch = Assert.Single(coordinator.IdleUpdateBatches);
        Assert.Equal(["ripgrep"], idleBatch);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is RunningAppsUpdateDialogViewModel);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is SelfUpdateDialogViewModel);
        Assert.Equal(2, selfUpdateLauncher.LaunchCalls.Count);
        Assert.Equal(2, lifetime.GracefulExitForSelfUpdateCount);

        // TriggerSelfUpdateCommand when user cancels does not launch or exit.
        dialog.CustomDialogHandler = (_, _) => Task.FromResult<object?>(false);
        await vm.TriggerSelfUpdateCommand.ExecuteAsync(winRackApp);
        Assert.Equal(2, selfUpdateLauncher.LaunchCalls.Count);
        Assert.Equal(2, lifetime.GracefulExitForSelfUpdateCount);
    }

    [Fact]
    public async Task AppsInstalledViewModelEnforcesGlobalScopeElevationAndHandlesPartialIdleAndAnalyzeFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await SeedScoopAppAsync(sandbox.ScoopGlobalRoot, mainBucket, "globaltool", "1.0.0", "1.1.0", ct);
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = false };
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);
        var coordinator = new StubAppUpdateCoordinator();

        using var nonElevatedVm = new AppsInstalledViewModel(
            sandbox.WorkspaceStore,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            static () => false,
            updateCoordinator: coordinator);

        await nonElevatedVm.RefreshCommand.ExecuteAsync(null);

        // Global scope filter without elevation sets ErrorBanner without calling coordinator.
        nonElevatedVm.ScopeFilter = ScoopScopeFilter.Global;
        await nonElevatedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(nonElevatedVm.ErrorBanner));
        Assert.Empty(coordinator.AnalyzeBatches);

        // All scope without elevation prompts user-only confirmation; declining aborts cleanly.
        nonElevatedVm.ScopeFilter = ScoopScopeFilter.All;
        await nonElevatedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Single(dialog.ConfirmationsShown);
        Assert.Empty(coordinator.AnalyzeBatches);

        // Analyze failure surfaces localized error banner.
        nonElevatedVm.ScopeFilter = ScoopScopeFilter.User;
        coordinator.NextBatchPlan = WinRackResult.Fail<AppUpdateBatchPlan>(WinRackErrorCode.GeneralError, "Scan error");
        await nonElevatedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(nonElevatedVm.ErrorBanner));

        // Partial idle batch failure surfaces partial error banner.
        coordinator.NextBatchPlan = WinRackResult.Ok(new AppUpdateBatchPlan(["ripgrep"], [], false));
        coordinator.NextIdleResult = WinRackResult.Ok(new IdleBatchUpdateResult(
            [],
            new Dictionary<string, WinRackFailure> { ["ripgrep"] = new WinRackFailure(WinRackErrorCode.GeneralError, "fail") }));
        await nonElevatedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Contains("ripgrep", nonElevatedVm.ErrorBanner, StringComparison.OrdinalIgnoreCase);

        // Elevated bulk update updates global idle app with --global flag.
        using var elevatedVm = new AppsInstalledViewModel(
            sandbox.WorkspaceStore,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            static () => true,
            updateCoordinator: coordinator);

        await elevatedVm.RefreshCommand.ExecuteAsync(null);
        elevatedVm.ScopeFilter = ScoopScopeFilter.Global;
        coordinator.NextBatchPlan = WinRackResult.Ok(new AppUpdateBatchPlan(["globaltool"], [], false));
        await elevatedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|update globaltool --global");
    }

    [Fact]
    public async Task OverviewAndSettingsViewModelsSurfaceDetachedSelfUpdateAndHonorBlockingTaskGuards()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await SeedScoopAppAsync(sandbox.ScoopUserRoot, mainBucket, "winrack", "1.0.0", "1.2.0", ct);

        var relaunchPath = Path.Combine(sandbox.ScoopUserRoot, "apps", "winrack", "current", "WinRack.App.exe");
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextCustomResult = true };
        var navigation = new FakeNavigationService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var lifetime = new FakeAppLifetimeService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var selfUpdateLauncher = new StubDetachedSelfUpdateLauncher(
            new DetachedSelfUpdateEligibility(true, false, Path.Combine(sandbox.ScoopUserRoot, "apps", "scoop", "current", "bin", "scoop.ps1"), relaunchPath));

        var vfoxEnv = new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: null,
            ExecutableSource: VfoxExecutableSource.None,
            Version: null,
            IsVersionSupported: false,
            IsScoopManaged: false,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml"));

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
                [],
                [],
                PassCount: 0,
                WarningCount: 0,
                ErrorCount: 0,
                DismissedCount: 0)),
        };

        using var overviewVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            new StubVfoxResolver(vfoxEnv),
            new StubEmptyVfoxService(),
            sandbox.ShortcutCatalogService,
            checkupEngine,
            new StubEmptyPathAnalyzer(),
            new StubEmptyProxyService(),
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            terminalInfraInspector: null,
            selfUpdateLauncher: selfUpdateLauncher,
            dialogService: dialog,
            taskDrawer: drawer,
            appLifetimeService: lifetime);

        await overviewVm.LoadCommand.ExecuteAsync(null);
        Assert.True(overviewVm.HasSelfUpdateAvailable);
        Assert.Contains("1.2.0", overviewVm.SelfUpdateSummary, StringComparison.Ordinal);

        await overviewVm.OpenSelfUpdateDialogCommand.ExecuteAsync(null);
        Assert.Single(selfUpdateLauncher.LaunchCalls);
        Assert.Equal(1, lifetime.GracefulExitForSelfUpdateCount);

        // SettingsViewModel: Load checks eligibility, CheckForUpdates unlocks ShowDetachedSelfUpdateButton.
        var releaseUri = new UriBuilder("https", "github.com") { Path = "/liusxml/winrack/releases/tag/v1.2.0" }.Uri;
        var updateChecker = new StubManualUpdateChecker((_, _) =>
            Task.FromResult(WinRackResult.Ok(new UpdateCheckResult(
                IsUpdateAvailable: true,
                CurrentVersion: "1.0.0",
                LatestVersion: "1.2.0",
                ReleaseUri: releaseUri,
                PublishedAtUtc: sandbox.TimeProvider.GetUtcNow()))));

        var settingsVm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            appVersion: "1.0.0",
            taskDrawer: drawer,
            selfUpdateLauncher: selfUpdateLauncher,
            appLifetimeService: lifetime);

        await settingsVm.LoadCommand.ExecuteAsync(null);
        Assert.True(settingsVm.IsDetachedSelfUpdateEligible);
        Assert.False(settingsVm.ShowDetachedSelfUpdateButton);

        await settingsVm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.True(settingsVm.ShowDetachedSelfUpdateButton);
        Assert.True(settingsVm.CanLaunchDetachedSelfUpdate);

        // Active tracked write operation blocks launching self-update cleanly.
        using (var trackedWrite = drawer.TrackWriteOperation())
        {
            await settingsVm.LaunchDetachedSelfUpdateCommand.ExecuteAsync(null);
            Assert.Single(selfUpdateLauncher.LaunchCalls);
            Assert.Equal(1, lifetime.GracefulExitForSelfUpdateCount);
            _ = trackedWrite;
        }

        // Launch failure sets ErrorBanner and does not exit.
        selfUpdateLauncher.NextLaunchResult = WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
            WinRackErrorCode.GeneralError,
            "Failed to spawn detached updater");
        await settingsVm.LaunchDetachedSelfUpdateCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(settingsVm.ErrorBanner));
        Assert.Equal(1, lifetime.GracefulExitForSelfUpdateCount);

        // Successful launch from Settings triggers graceful exit.
        selfUpdateLauncher.NextLaunchResult = WinRackResult.Ok(
            new DetachedSelfUpdateLaunchResult(4242, Path.Combine(sandbox.RootDirectory, "updater.ps1"), relaunchPath));
        await settingsVm.LaunchDetachedSelfUpdateCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorBanner);
        Assert.Equal(2, lifetime.GracefulExitForSelfUpdateCount);

        // Ineligible launcher sets ErrorBanner cleanly when triggered directly.
        selfUpdateLauncher.NextEligibility = WinRackResult.Ok(
            new DetachedSelfUpdateEligibility(false, false, null, null, "Not Scoop managed"));
        await overviewVm.OpenSelfUpdateDialogCommand.ExecuteAsync(null);
        // Cached eligibility on overviewVm succeeded once; force reload to re-probe ineligibility.
        await overviewVm.RefreshCommand.ExecuteAsync(null);
        Assert.False(overviewVm.HasSelfUpdateAvailable);
        await overviewVm.OpenSelfUpdateDialogCommand.ExecuteAsync(null);
        Assert.Equal("Not Scoop managed", overviewVm.ErrorBanner);
    }

    [Fact]
    public void GuiDependencyInjectionContainerResolvesAllSlice7ViewModelsWithLifetimeService()
    {
        var services = new ServiceCollection();
        services
            .AddWinRackCoreFoundation(ProcessRole.Gui)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration()
            .AddWinRackPresentation();
        services.AddSingleton<ILocalizationService>(new FakeLocalizationService());
        services.AddSingleton<INavigationService>(new FakeNavigationService());
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        services.AddSingleton<IClipboardService>(new FakeClipboardService());
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IShellLauncher>(new FakeShellLauncher());
        services.AddSingleton<IAppLifetimeService>(new FakeAppLifetimeService());

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IAppUpdateCoordinator>());
        Assert.NotNull(provider.GetRequiredService<IDetachedSelfUpdateLauncher>());
        Assert.NotNull(provider.GetRequiredService<AppsInstalledViewModel>());
        Assert.NotNull(provider.GetRequiredService<OverviewViewModel>());
        Assert.NotNull(provider.GetRequiredService<SettingsViewModel>());
    }

    private static async Task SeedScoopAppAsync(
        string scoopRoot,
        string mainBucketDir,
        string appName,
        string installedVersion,
        string catalogVersion,
        CancellationToken cancellationToken)
    {
        var verDir = Path.Combine(scoopRoot, "apps", appName, installedVersion);
        var curDir = Path.Combine(scoopRoot, "apps", appName, "current");
        Directory.CreateDirectory(verDir);
        Directory.CreateDirectory(curDir);
        await File.WriteAllTextAsync(
            Path.Combine(curDir, "manifest.json"),
            $$"""{"version":"{{installedVersion}}","description":"Test package {{appName}}"}""",
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(curDir, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":false}""",
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(mainBucketDir, $"{appName}.json"),
            $$"""{"version":"{{catalogVersion}}","description":"Test package {{appName}}"}""",
            cancellationToken);
    }

    private sealed class StubAppUpdateCoordinator : IAppUpdateCoordinator
    {
        public WinRackResult<AppUpdateBatchPlan> NextBatchPlan { get; set; } =
            WinRackResult.Ok(new AppUpdateBatchPlan([], [], false));

        public WinRackResult<IdleBatchUpdateResult> NextIdleResult { get; set; } =
            WinRackResult.Ok(new IdleBatchUpdateResult([], new Dictionary<string, WinRackFailure>()));

        public WinRackResult<OccupiedAppUpdateResult> NextCoordinateOutcome { get; set; } =
            WinRackResult.Ok(new OccupiedAppUpdateResult("app", true, 1, 0, []));

        public List<IReadOnlyList<string>> AnalyzeBatches { get; } = [];

        public List<IReadOnlyList<string>> IdleUpdateBatches { get; } = [];

        public List<OccupiedAppUpdateRequest> CoordinateRequests { get; } = [];

        public ValueTask<WinRackResult<AppUpdateBatchPlan>> AnalyzeUpdateBatchAsync(
            IReadOnlyList<string> targetAppNames,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AnalyzeBatches.Add([.. targetAppNames]);
            return ValueTask.FromResult(NextBatchPlan);
        }

        public ValueTask<WinRackResult<IdleBatchUpdateResult>> ExecuteIdleUpdatesAsync(
            IReadOnlyList<string> idleApps,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            _ = onOutputLine;
            cancellationToken.ThrowIfCancellationRequested();
            IdleUpdateBatches.Add([.. idleApps]);
            return ValueTask.FromResult(NextIdleResult);
        }

        public ValueTask<WinRackResult<OccupiedAppUpdateResult>> CoordinateOccupiedAppUpdateAsync(
            OccupiedAppUpdateRequest request,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            _ = onOutputLine;
            cancellationToken.ThrowIfCancellationRequested();
            CoordinateRequests.Add(request);
            return ValueTask.FromResult(NextCoordinateOutcome);
        }
    }

    private sealed class StubDetachedSelfUpdateLauncher : IDetachedSelfUpdateLauncher
    {
        public StubDetachedSelfUpdateLauncher(DetachedSelfUpdateEligibility initialEligibility)
        {
            NextEligibility = WinRackResult.Ok(initialEligibility);
            NextLaunchResult = WinRackResult.Ok(new DetachedSelfUpdateLaunchResult(
                5555,
                Path.Combine(Path.GetTempPath(), "winrack-selfupdate.ps1"),
                initialEligibility.RelaunchExecutablePath ?? string.Empty));
        }

        public WinRackResult<DetachedSelfUpdateEligibility> NextEligibility { get; set; }

        public WinRackResult<DetachedSelfUpdateLaunchResult> NextLaunchResult { get; set; }

        public List<DetachedSelfUpdateOptions> LaunchCalls { get; } = [];

        public ValueTask<WinRackResult<DetachedSelfUpdateEligibility>> CheckEligibilityAsync(
            string? currentExecutablePath = null,
            CancellationToken cancellationToken = default)
        {
            _ = currentExecutablePath;
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(NextEligibility);
        }

        public ValueTask<WinRackResult<DetachedSelfUpdateLaunchResult>> LaunchDetachedSelfUpdateAsync(
            DetachedSelfUpdateOptions options,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LaunchCalls.Add(options);
            return ValueTask.FromResult(NextLaunchResult);
        }
    }

    private sealed class StubVfoxResolver(VfoxEnvironmentInfo env) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(env);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));
    }

    private sealed class StubEmptyVfoxService : IVfoxService
    {
        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<VfoxEnvironmentInfo>(WinRackErrorCode.GeneralError));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>([]));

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
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxDoctorReport(true, [], string.Empty, true)));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }

    private sealed class StubEmptyPathAnalyzer : IPathConflictAnalyzer
    {
        private static readonly PathConflictAnalysisReport EmptyReport =
            new(DateTimeOffset.UnixEpoch, [], [], VfoxDoctorReport: null, VfoxDoctorIssues: [], VfoxUnavailableReason: null);

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(EmptyReport));

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeWithSettingsAsync(WinRackSettings? settings, IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(EmptyReport));
    }

    private sealed class StubEmptyProxyService : IUnifiedProxyService
    {
        private static readonly UnifiedProxySnapshot EmptySnapshot = new(
            ScoopDetected: true,
            ScoopConfigPath: null,
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: false,
            VfoxConfigPath: null,
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: true,
            EffectiveEndpointDisplay: null);

        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(EmptySnapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(EmptySnapshot, false, false, null, null)));
    }
}
