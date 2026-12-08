using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class LocalizationAndAppsViewModelTests
{
    [Fact]
    public void ErrorCodeLocalizerTranslatesErrorCodesRedactsDetailsAndResolvesRuleTitles()
    {
        var localization = new FakeLocalizationService();
        localization.SetResource("CheckupRule_Aria2_Title", "Localized Aria2 Title");
        var localizer = new ErrorCodeLocalizer(localization);

        Assert.Equal(localization, localizer.Localization);

        localization.CurrentLanguage = WinRackLanguage.EnUs;
        var enMsg = localizer.GetErrorMessage(WinRackErrorCode.LockBusy);
        Assert.Contains("another", enMsg, StringComparison.OrdinalIgnoreCase);

        localization.CurrentLanguage = WinRackLanguage.ZhCn;
        var zhCnMsg = localizer.GetErrorMessage(WinRackErrorCode.LockBusy);
        Assert.NotEqual(enMsg, zhCnMsg);

        localization.CurrentLanguage = WinRackLanguage.ZhTw;
        var zhTwMsg = localizer.GetErrorMessage(WinRackErrorCode.LockBusy);
        Assert.NotEqual(enMsg, zhTwMsg);

        var formatted = localizer.FormatFailure(new WinRackFailure(
            WinRackErrorCode.NetworkError,
            "Proxy failed https://alice:secret123@proxy.local:8080"));
        Assert.DoesNotContain("secret123", formatted, StringComparison.Ordinal);

        Assert.Equal("Localized Aria2 Title", localizer.GetCheckupRuleTitle("baseline.aria2", "Fallback Aria2"));
        Assert.Equal("Fallback LongPaths", localizer.GetCheckupRuleTitle("baseline.long-paths", "Fallback LongPaths"));
        Assert.Equal("Unknown Rule", localizer.GetCheckupRuleTitle("custom.unknown", "Unknown Rule"));
    }

    [Fact]
    public async Task TaskDrawerViewModelStreamsSanitizedLogsPreventsOverlapAndHandlesCancellationShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        localization.SetResource("TaskDrawer_Running", "Running now");
        localization.SetResource("TaskDrawer_Succeeded", "All done");
        var localizer = new ErrorCodeLocalizer(localization);
        var clipboard = new FakeClipboardService();
        var dispatcher = new InlineUiDispatcher();

        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        Assert.Equal(TaskExecutionState.Idle, drawer.State);
        Assert.False(drawer.IsRunning);
        Assert.False(drawer.IsExpanded);

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runningTask = drawer.RunTaskAsync(
            "Install Test Package",
            async (onLine, taskCt) =>
            {
                onLine(new ProcessOutputLine(
                    "\x1B[32mDownloading https://alice:secretpw@mirror.local/pkg.7z\x1B[0m",
                    IsStandardError: false));
                startedTcs.TrySetResult();
                await releaseTcs.Task.WaitAsync(taskCt);
                return WinRackResult.Ok();
            },
            ct);

        await startedTcs.Task.WaitAsync(ct);

        // Concurrent task execution returns LockBusy immediately.
        var overlapOutcome = await drawer.RunTaskAsync("Duplicate", (_, _) => Task.FromResult(WinRackResult.Ok()), ct);
        Assert.True(overlapOutcome.TryGetFailure(out var overlapFailure));
        Assert.Equal(WinRackErrorCode.LockBusy, overlapFailure.Code);

        releaseTcs.TrySetResult();
        var completed = await runningTask;
        Assert.True(completed.IsSuccess);
        Assert.Equal(TaskExecutionState.Succeeded, drawer.State);
        Assert.Equal("All done", drawer.StatusMessage);
        Assert.Equal(1, drawer.LineCount);
        Assert.DoesNotContain("\x1B", drawer.LogEntries[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secretpw", drawer.LogEntries[0].Text, StringComparison.Ordinal);

        drawer.CopyLogsCommand.Execute(null);
        Assert.NotNull(clipboard.LastCopiedText);
        Assert.DoesNotContain("secretpw", clipboard.LastCopiedText, StringComparison.Ordinal);

        drawer.ToggleExpandedCommand.Execute(null);
        Assert.False(drawer.IsExpanded);
        drawer.ToggleExpandedCommand.Execute(null);
        Assert.True(drawer.IsExpanded);
        drawer.CloseDrawerCommand.Execute(null);
        Assert.False(drawer.IsExpanded);

        // Verify ring cap of 500 entries and failed / cancelled states + shutdown wait.
        var manyResult = await drawer.RunTaskAsync(
            "Burst Fail",
            (onLine, _) =>
            {
                for (var i = 0; i < TaskDrawerViewModel.MaxLogEntries + 25; i++)
                {
                    onLine(new ProcessOutputLine($"line-{i}", IsStandardError: false));
                }

                return Task.FromResult(WinRackResult.Fail(WinRackErrorCode.GeneralError, "ExitCode=2"));
            },
            ct);
        Assert.True(manyResult.IsFailure);
        Assert.Equal(TaskExecutionState.Failed, drawer.State);
        Assert.Equal(TaskDrawerViewModel.MaxLogEntries, drawer.LineCount);

        drawer.ClearLogsCommand.Execute(null);
        Assert.Equal(0, drawer.LineCount);
        drawer.CopyLogsCommand.Execute(null);

        // Cancel a long-running task cleanly via Shutdown helper.
        var longStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellableTask = drawer.RunTaskAsync(
            "Long Task",
            async (_, taskCt) =>
            {
                longStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, taskCt);
                return WinRackResult.Ok();
            },
            ct);
        await longStarted.Task.WaitAsync(ct);

        Assert.True(drawer.CancelCurrentTaskCommand.CanExecute(null));
        var shutdownDrained = await drawer.CancelAndWaitForShutdownAsync(TimeSpan.FromMilliseconds(300));
        Assert.True(shutdownDrained);
        var cancelledOutcome = await cancellableTask;
        Assert.True(cancelledOutcome.TryGetFailure(out var cancelFail));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelFail.Code);
        Assert.Equal(TaskExecutionState.Cancelled, drawer.State);
    }

    [Fact]
    public async Task MainShellAndPlaceholderViewModelsHandleNavigationPlaceholdersEscAndCorruptSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await File.WriteAllTextAsync(sandbox.PathProvider.SettingsFilePath, "{corrupt json", ct);

        var localization = new FakeLocalizationService();
        localization.SetResource("Placeholder_Sdks_Title", "SDK Manager");
        localization.SetResource("Placeholder_BadgeFormat", "Target: {0}");
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using var shell = new MainShellViewModel(
            navigation,
            localization,
            drawer,
            sandbox.SettingsStore,
            dispatcher);

        await shell.InitializeAsync(ct);
        Assert.True(shell.IsInitialized);
        Assert.True(shell.HasCorruptSettingsWarning);
        Assert.False(string.IsNullOrWhiteSpace(shell.StatusBannerMessage));
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);

        shell.DismissStatusBannerCommand.Execute(null);
        Assert.False(shell.HasCorruptSettingsWarning);
        Assert.Null(shell.StatusBannerMessage);

        shell.NavigateToCommand.Execute(AppPageKey.Sdks);
        Assert.Equal(AppPageKey.Placeholder, navigation.CurrentPage);
        var sdksReq = Assert.IsType<PlaceholderNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("Sdks", sdksReq.FeatureDomainKey);
        Assert.Equal("Phase 3", sdksReq.TargetPhaseLabel);
        Assert.Equal(AppPageKey.Sdks, shell.SelectedPage);

        var placeholderVm = new PlaceholderPageViewModel(sdksReq.FeatureDomainKey, sdksReq.TargetPhaseLabel, localization);
        Assert.Equal("SDK Manager", placeholderVm.Title);
        Assert.Equal("Target: Phase 3", placeholderVm.BadgeText);
        Assert.Contains("Phase 3", placeholderVm.Description, StringComparison.Ordinal);

        shell.SelectedPage = AppPageKey.Run;
        Assert.Equal(AppPageKey.Placeholder, navigation.CurrentPage);
        var runReq = Assert.IsType<PlaceholderNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("Phase 2", runReq.TargetPhaseLabel);

        shell.NavigateToCommand.Execute(AppPageKey.Settings);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);

        drawer.IsExpanded = true;
        shell.HandleEscapeKeyCommand.Execute(null);
        Assert.False(drawer.IsExpanded);

        shell.Dispose();
        navigation.NavigateTo(AppPageKey.Apps);
        Assert.Equal(AppPageKey.Settings, shell.SelectedPage);
    }

    [Fact]
    public async Task AppsViewModelsCoordinateRealWorkspaceScanningCommandsRuntimeGuardsAndDefenderExclusion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var observedSettings = new List<WinRackSettings?>();
        var executor = new StubScoopCommandExecutor((args, options, _) =>
        {
            observedSettings.Add(options?.Settings);
            options?.OnOutputLine?.Invoke(new ProcessOutputLine($"Running {string.Join(' ', args)}", IsStandardError: false));
            if (args.Contains("failpkg", StringComparer.OrdinalIgnoreCase))
            {
                return Task.FromResult(WinRackResult.Ok(new ScoopCommandExecutionResult(2, string.Empty, "boom", TimeSpan.FromMilliseconds(5))));
            }

            return Task.FromResult(WinRackResult.Ok(new ScoopCommandExecutionResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(5))));
        });

        using var installedVm = new AppsInstalledViewModel(sandbox.WorkspaceStore, executor, sandbox.SettingsStore, drawer, dialog, shellLauncher, localizer, dispatcher);
        using var exploreVm = new AppsExploreViewModel(sandbox.WorkspaceStore, executor, sandbox.SettingsStore, drawer, dialog, shellLauncher, localizer, dispatcher);
        using var bucketsVm = new AppsBucketsViewModel(sandbox.WorkspaceStore, executor, sandbox.SettingsStore, drawer, dialog, localizer, dispatcher);

        await installedVm.RefreshCommand.ExecuteAsync(null);

        // Installed VM verifies User + Global scoping, NotesExtractor substitution, URL/path guards, and commands.
        Assert.Equal(3, installedVm.FilteredApps.Count);
        installedVm.ScopeFilter = ScoopScopeFilter.User;
        Assert.Equal(2, installedVm.FilteredApps.Count);
        installedVm.SelectedApp = installedVm.FilteredApps.Single(static a => a.Name == "ripgrep");
        Assert.Contains(installedVm.SelectedAppNotes, n => n.Contains("Installed ripgrep v14.1.0 (64bit)", StringComparison.Ordinal));

        installedVm.OpenAppDirectoryCommand.Execute(installedVm.SelectedApp);
        Assert.Single(shellLauncher.RevealedPaths);
        installedVm.OpenHomepageCommand.Execute(installedVm.SelectedApp);
        Assert.Single(shellLauncher.OpenedUrls);

        installedVm.ScopeFilter = ScoopScopeFilter.Global;
        var globalApp = Assert.Single(installedVm.FilteredApps);
        Assert.Equal("git", globalApp.Name);
        installedVm.OpenHomepageCommand.Execute(globalApp);
        Assert.Single(shellLauncher.OpenedUrls); // javascript: URI ignored cleanly.

        installedVm.ScopeFilter = ScoopScopeFilter.All;
        installedVm.SearchQuery = "regex";
        var filteredApp = Assert.Single(installedVm.FilteredApps);
        installedVm.SearchQuery = string.Empty;

        await installedVm.UpdateAppCommand.ExecuteAsync(filteredApp);
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        await installedVm.HoldAppCommand.ExecuteAsync(filteredApp);
        await installedVm.UnholdAppCommand.ExecuteAsync(filteredApp);

        dialog.NextConfirmationResult = false;
        var beforeUninstallCount = executor.RecordedCommands.Count;
        await installedVm.UninstallAppCommand.ExecuteAsync(filteredApp);
        Assert.Equal(beforeUninstallCount, executor.RecordedCommands.Count);

        dialog.NextConfirmationResult = true;
        await installedVm.UninstallAppCommand.ExecuteAsync(filteredApp);
        Assert.Contains(executor.RecordedCommands, c => c.Count >= 2 && c[0] == "uninstall");

        // Explore VM verifies catalog search, runtime SDK warning dialog, override bypass, and homepage safety.
        await exploreVm.RefreshCatalogCommand.ExecuteAsync(null);
        Assert.Equal(["main"], exploreVm.AvailableBuckets);
        Assert.Equal(2, exploreVm.SearchResults.Count);

        Assert.True(AppsExploreViewModel.IsManagedRuntimePackage("main/openjdk21"));
        Assert.False(AppsExploreViewModel.IsManagedRuntimePackage("main/ripgrep"));

        var openjdk = exploreVm.SearchResults.Single(e => e.PackageName == "openjdk21");
        dialog.NextConfirmationResult = false;
        var beforeRuntimeInstallCount = executor.RecordedCommands.Count;
        await exploreVm.InstallPackageCommand.ExecuteAsync(openjdk);
        Assert.Equal(beforeRuntimeInstallCount, executor.RecordedCommands.Count);

        exploreVm.AllowRuntimePackageOverride = true;
        await exploreVm.InstallPackageCommand.ExecuteAsync(openjdk);
        Assert.Contains(executor.RecordedCommands, c => c.SequenceEqual(["install", "main/openjdk21"]));

        exploreVm.SearchQuery = "regex";
        exploreVm.SelectedBucketFilter = "main";
        var searchEntry = Assert.Single(exploreVm.SearchResults);
        exploreVm.OpenHomepageCommand.Execute(searchEntry);
        Assert.Equal(2, shellLauncher.OpenedUrls.Count);

        // Buckets VM verifies AddBucket validation, valid add, known bucket add, and remove confirmation.
        var initialBucket = Assert.Single(bucketsVm.Buckets);
        bucketsVm.NewBucketName = "extras";
        bucketsVm.NewBucketRemoteUrl = "https://user:secret@github.com/ScoopInstaller/Extras";
        await bucketsVm.AddBucketCommand.ExecuteAsync(null);
        Assert.NotNull(bucketsVm.ErrorBanner);

        bucketsVm.NewBucketRemoteUrl = "https://github.com/ScoopInstaller/Extras";
        await bucketsVm.AddBucketCommand.ExecuteAsync(null);
        Assert.Null(bucketsVm.ErrorBanner);
        Assert.Equal(string.Empty, bucketsVm.NewBucketName);

        await bucketsVm.AddKnownBucketCommand.ExecuteAsync("versions");
        dialog.NextConfirmationResult = false;
        await bucketsVm.RemoveBucketCommand.ExecuteAsync(initialBucket);
        dialog.NextConfirmationResult = true;
        await bucketsVm.RemoveBucketCommand.ExecuteAsync(initialBucket);
        Assert.Contains(executor.RecordedCommands, c => c.SequenceEqual(["bucket", "rm", "main"]));

        // Propagate saved customScoopRoot into Scoop command options AND surface error banner when custom root is missing.
        await sandbox.SettingsStore.SaveAsync(
            new WinRackSettings { CustomScoopRoot = sandbox.ScoopUserRoot },
            recordSnapshot: false,
            cancellationToken: ct);
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Equal(sandbox.ScoopUserRoot, observedSettings[^1]?.CustomScoopRoot);

        await installedVm.UpdateAppCommand.ExecuteAsync(new ScoopInstalledApp(
            "failpkg",
            ScoopScope.User,
            "1.0.0",
            sandbox.ScoopUserRoot,
            sandbox.ScoopUserRoot,
            sandbox.ScoopUserRoot,
            "main",
            "64bit",
            null,
            null,
            null,
            [],
            new ScoopPrimaryExecutableResolution(null, [], false),
            false,
            null));
        Assert.NotNull(installedVm.ErrorBanner);

        await sandbox.SettingsStore.SaveAsync(
            new WinRackSettings { CustomScoopRoot = Path.Combine(sandbox.RootDirectory, "missing-scoop") },
            recordSnapshot: false,
            cancellationToken: ct);
        await installedVm.RefreshCommand.ExecuteAsync(null);
        await exploreVm.RefreshCatalogCommand.ExecuteAsync(null);
        await bucketsVm.RefreshCommand.ExecuteAsync(null);
        Assert.True(installedVm.HasInvalidCustomScoopRoot);
        Assert.NotNull(installedVm.ErrorBanner);
        Assert.NotNull(exploreVm.ErrorBanner);
        Assert.NotNull(bucketsVm.ErrorBanner);

        // Future schemaVersion settings failure blocks both refresh and write execution cleanly without fallback.
        await File.WriteAllTextAsync(sandbox.PathProvider.SettingsFilePath, """{"schemaVersion":99}""", ct);
        await installedVm.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(installedVm.ErrorBanner);
        var blockedCount = executor.RecordedCommands.Count;
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Equal(blockedCount, executor.RecordedCommands.Count);
        Assert.NotNull(installedVm.ErrorBanner);
    }

    [Fact]
    public async Task AppsMaintenanceViewModelRunsCheckupAppliesFixesTogglesDismissAndExecutesManualDefenderExclusion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        localization.SetResource("CheckupRule_LongPaths_Title", "Windows Long Paths");
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var context = new CheckupContext(
            new ScoopRootResolution(sandbox.ScoopUserRoot, ScoopRootSource.EnvironmentVariable, true, null, false),
            new WinRackSettings(),
            null,
            [],
            [],
            sandbox.PathProvider.DataRoot);

        var report = new CheckupReport(
            sandbox.TimeProvider.GetUtcNow(),
            context,
            [
                new CheckupItemResult(
                    "baseline.long-paths",
                    CheckupRuleCategory.Baseline,
                    "Long Paths",
                    "LongPathsEnabled is 0",
                    CheckupSeverity.Warning,
                    RequiresElevation: true,
                    CanAutoFix: true),
                new CheckupItemResult(
                    "health.disk-health",
                    CheckupRuleCategory.SystemHealth,
                    "Disk Health",
                    "NTFS ok",
                    CheckupSeverity.Pass,
                    RequiresElevation: false,
                    CanAutoFix: false),
            ],
            [new CheckupOutputNotice("defender", CheckupSeverity.Warning, "WARN Windows Defender slows Scoop")],
            PassCount: 1,
            WarningCount: 1,
            ErrorCount: 0,
            DismissedCount: 0);

        var checkupEngine = new StubCheckupEngine { NextRunResult = WinRackResult.Ok(report) };
        var elevationHelper = new StubElevationHelper((req, _) => ValueTask.FromResult(
            WinRackResult.Ok(new ElevatedActionResponse(Success: true))));
        var executor = new StubScoopCommandExecutor((_, _, _) => Task.FromResult(
            WinRackResult.Ok(new ScoopCommandExecutionResult(0, "cleaned", string.Empty, TimeSpan.FromMilliseconds(5)))));

        var vm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, elevationHelper, drawer, dialog, localizer, dispatcher);

        // Standalone manual Defender exclusion triggers checkup first if null, shows confirmation, and invokes UAC allowlist.
        dialog.NextConfirmationResult = false;
        await vm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.Empty(elevationHelper.Requests);

        dialog.NextConfirmationResult = true;
        await vm.AddDefenderExclusionCommand.ExecuteAsync(null);
        var exclusionReq = Assert.Single(elevationHelper.Requests);
        Assert.Equal(ElevatedActionKind.AddDefenderExclusion, exclusionReq.Kind);
        Assert.Equal(sandbox.ScoopUserRoot, exclusionReq.TargetPath);
        Assert.Null(vm.ErrorBanner);

        // Baseline fix with UAC prompt.
        var longPathItem = Assert.Single(vm.BaselineItems);
        Assert.Equal("Windows Long Paths", longPathItem.Title);
        await vm.ApplyRuleFixCommand.ExecuteAsync(longPathItem);
        Assert.Contains("baseline.long-paths", checkupEngine.AppliedFixes);

        // Baseline dismissal toggle + cleanup.
        await vm.ToggleDismissRuleCommand.ExecuteAsync(longPathItem);
        Assert.Contains(("baseline.long-paths", true), checkupEngine.DismissChanges);

        vm.IncludeExternalScoopCheckup = true;
        await vm.CleanupScoopCommand.ExecuteAsync(true);
        Assert.Contains(executor.RecordedCommands, c => c.SequenceEqual(["cleanup", "*", "--cache"]));
        Assert.Contains(true, checkupEngine.IncludeExternalCalls);

        // Error branches: failed fix, failed dismiss, missing Scoop root on Defender exclusion, and failed Elevation response.
        checkupEngine.NextFixResult = WinRackResult.Fail(WinRackErrorCode.GeneralError, "fix error");
        await vm.ApplyRuleFixCommand.ExecuteAsync(longPathItem);
        Assert.NotNull(vm.ErrorBanner);
        checkupEngine.NextFixResult = WinRackResult.Ok();

        checkupEngine.NextDismissResult = WinRackResult.Fail(WinRackErrorCode.GeneralError, "dismiss error");
        await vm.ToggleDismissRuleCommand.ExecuteAsync(longPathItem);
        Assert.NotNull(vm.ErrorBanner);
        checkupEngine.NextDismissResult = WinRackResult.Ok();

        // Non-success elevation response (Success=false).
        elevationHelper = new StubElevationHelper((_, _) => ValueTask.FromResult(
            WinRackResult.Ok(new ElevatedActionResponse(Success: false, WinRackErrorCode.GeneralError, "defender err"))));
        var failedResponseVm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, elevationHelper, drawer, dialog, localizer, dispatcher);
        await failedResponseVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(failedResponseVm.ErrorBanner);

        // Denied / failed UAC elevation surfaces structured error banner cleanly, and missing Scoop root blocks exclusion.
        elevationHelper = new StubElevationHelper((_, _) => ValueTask.FromResult(
            WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.ElevationDenied, "UAC cancelled")));
        var deniedVm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, elevationHelper, drawer, dialog, localizer, dispatcher);
        await deniedVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(deniedVm.ErrorBanner);

        checkupEngine.NextRunResult = WinRackResult.Ok(report with
        {
            Context = context with { Roots = new ScoopRootResolution(null, ScoopRootSource.None, false, null, false) },
        });
        await deniedVm.RunCheckupCommand.ExecuteAsync(null);
        await deniedVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(deniedVm.ErrorBanner);

        checkupEngine.NextRunResult = WinRackResult.Fail<CheckupReport>(WinRackErrorCode.GeneralError, "checkup failed");
        await deniedVm.RunCheckupCommand.ExecuteAsync(null);
        Assert.NotNull(deniedVm.ErrorBanner);
    }

    [Fact]
    public async Task SettingsViewModelHandlesValidationPersistenceUpdatesAndConflictCheckedChangeJournalRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();

        var updateChecker = new StubManualUpdateChecker((ver, _) => Task.FromResult(
            WinRackResult.Ok(new UpdateCheckResult(
                IsUpdateAvailable: true,
                CurrentVersion: ver,
                LatestVersion: "1.1.0",
                ReleaseUri: new Uri("https://github.com/liusxml/winrack/releases/tag/v1.1.0"),
                PublishedAtUtc: sandbox.TimeProvider.GetUtcNow()))));

        var vm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            appVersion: "1.0.0");

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(sandbox.ScoopUserRoot, vm.ResolvedScoopRoot);
        Assert.False(vm.LanguageRestartNoticeVisible);

        // Changing language raises restart notice; invalid customScoopRoot blocks saving cleanly.
        vm.SelectedTheme = WinRackTheme.Dark;
        vm.SelectedLanguage = WinRackLanguage.ZhCn;
        Assert.True(vm.LanguageRestartNoticeVisible);

        vm.CustomScoopRoot = Path.Combine(sandbox.RootDirectory, "invalid-scoop-root");
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        Assert.Empty(vm.Snapshots);

        // Browse valid Scoop root and save cleanly with ChangeJournal snapshot recorded.
        dialog.NextPickedFolder = sandbox.ScoopUserRoot;
        await vm.BrowseCustomScoopRootCommand.ExecuteAsync(null);
        Assert.Equal(sandbox.ScoopUserRoot, vm.CustomScoopRoot);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorBanner);
        Assert.True(vm.LanguageRestartNoticeVisible);
        var initialSnapshot = Assert.Single(vm.Snapshots);
        Assert.NotEmpty(initialSnapshot.SnapshotId);

        // Save a second snapshot (clearing CustomScoopRoot) and verify logs folder + manual update check.
        vm.ClearCustomScoopRootCommand.Execute(null);
        vm.SelectedTheme = WinRackTheme.Light;
        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Snapshots.Count);

        vm.OpenLogsFolderCommand.Execute(null);
        Assert.Single(shellLauncher.RevealedPaths);

        await vm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.NotNull(vm.LatestUpdate);
        Assert.True(vm.LatestUpdate.IsUpdateAvailable);
        vm.OpenReleaseUrlCommand.Execute(null);
        Assert.Single(shellLauncher.OpenedUrls);

        // Simulate external out-of-band edit to settings.json so rollback detects conflict and prompts before force rollback.
        var externalModified = new WinRackSettings { Theme = WinRackTheme.System, Language = WinRackLanguage.ZhTw };
        await File.WriteAllTextAsync(
            sandbox.PathProvider.SettingsFilePath,
            JsonSerializer.Serialize(externalModified, FoundationJsonContext.Default.WinRackSettings),
            ct);

        var latestSnapshot = vm.Snapshots.Single(s => s.SnapshotId != initialSnapshot.SnapshotId);
        dialog.NextConfirmationResult = false;
        await vm.RollbackSnapshotCommand.ExecuteAsync(latestSnapshot);
        Assert.Equal(WinRackTheme.Light, vm.SelectedTheme); // Rollback aborted when user declines conflict overwrite.

        dialog.NextConfirmationResult = true;
        await vm.RollbackSnapshotCommand.ExecuteAsync(latestSnapshot);
        Assert.Equal(WinRackTheme.Dark, vm.SelectedTheme);
        Assert.NotNull(vm.StatusMessage);

        // Clean (no-conflict) rollback restores first snapshot cleanly.
        await vm.RefreshSnapshotsCommand.ExecuteAsync(null);
        var firstSnapshot = vm.Snapshots[^1];
        await vm.RollbackSnapshotCommand.ExecuteAsync(firstSnapshot);

        // Verify up-to-date and failing update check branches.
        var upToDateChecker = new StubManualUpdateChecker((ver, _) => Task.FromResult(
            WinRackResult.Ok(new UpdateCheckResult(
                IsUpdateAvailable: false,
                CurrentVersion: ver,
                LatestVersion: ver,
                ReleaseUri: new Uri("https://github.com/liusxml/winrack/releases/tag/v1.0.0"),
                PublishedAtUtc: null))));
        var upToDateVm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            upToDateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher);
        await upToDateVm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Contains("up to date", upToDateVm.UpdateStatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var failingUpdateChecker = new StubManualUpdateChecker((_, _) => Task.FromResult(
            WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, "offline")));
        var failingUpdateVm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            failingUpdateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher);
        await failingUpdateVm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.NotNull(failingUpdateVm.ErrorBanner);

        // Verify DI registration helper resolves all Shell / Apps / Settings ViewModels without coordinator facades.
        var services = new ServiceCollection();
        services.AddSingleton<IWinRackPathProvider>(sandbox.PathProvider);
        services.AddSingleton<ICrossProcessLockManager>(sandbox.LockManager);
        services.AddSingleton<IChangeJournal>(sandbox.ChangeJournal);
        services.AddSingleton(sandbox.SettingsStore);
        services.AddSingleton(sandbox.ScoopPathResolver);
        services.AddSingleton(sandbox.WorkspaceStore);
        services.AddSingleton<IScoopCommandExecutor>(new StubScoopCommandExecutor((_, _, _) =>
            Task.FromResult(WinRackResult.Ok(new ScoopCommandExecutionResult(0, string.Empty, string.Empty, TimeSpan.Zero)))));
        services.AddSingleton<ICheckupEngine>(new StubCheckupEngine());
        services.AddSingleton<IElevationHelper>(new StubElevationHelper((_, _) =>
            ValueTask.FromResult(WinRackResult.Ok(new ElevatedActionResponse(true)))));
        services.AddSingleton<IManualUpdateChecker>(updateChecker);
        services.AddSingleton(sandbox.TimeProvider as TimeProvider);
        services.AddSingleton<ILocalizationService>(localization);
        services.AddSingleton<INavigationService>(new FakeNavigationService());
        services.AddSingleton<IDialogService>(dialog);
        services.AddSingleton<IUiDispatcher>(dispatcher);
        services.AddSingleton<IClipboardService>(new FakeClipboardService());
        services.AddSingleton<IShellLauncher>(shellLauncher);
        services.AddWinRackPresentation();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<MainShellViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsInstalledViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsExploreViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsBucketsViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsMaintenanceViewModel>());
        Assert.NotNull(provider.GetRequiredService<SettingsViewModel>());
    }
}
