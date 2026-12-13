using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Core.DependencyInjection;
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
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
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
        localization.SetResource("CheckupRule_Aria2_Hint", "Localized Aria2 Hint");
        localization.SetResource("CheckupRule_CoreTools_HelpersHint", "Localized CoreTools Helpers Hint");
        localization.SetResource("CheckupRule_CoreTools_Hint", "Localized CoreTools Error Hint");
        localization.SetResource("CheckupRule_PolicyLocked_Hint", "Localized Policy Locked Hint");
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
        Assert.Contains("Settings", formatted, StringComparison.OrdinalIgnoreCase);

        var lockBusyFormatted = localizer.FormatFailure(new WinRackFailure(WinRackErrorCode.LockBusy, "Lock busy"));
        Assert.Contains("try again", lockBusyFormatted, StringComparison.OrdinalIgnoreCase);

        var devModeFormatted = localizer.FormatFailure(new WinRackFailure(WinRackErrorCode.DeveloperModeDisabled, "Disabled"));
        Assert.Contains("Developer Mode", devModeFormatted, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Localized Aria2 Title", localizer.GetCheckupRuleTitle("baseline.aria2", "Fallback Aria2"));
        Assert.Equal("Fallback LongPaths", localizer.GetCheckupRuleTitle("baseline.long-paths", "Fallback LongPaths"));
        Assert.Equal("Unknown Rule", localizer.GetCheckupRuleTitle("custom.unknown", "Unknown Rule"));

        Assert.Equal("Keep pass hint", localizer.GetCheckupRuleRemediation("baseline.aria2", CheckupSeverity.Pass, "Keep pass hint"));
        Assert.Null(localizer.GetCheckupRuleRemediation("baseline.aria2", CheckupSeverity.Pass, null));
        Assert.Equal("Localized Policy Locked Hint", localizer.GetCheckupRuleRemediation("baseline.long-paths", CheckupSeverity.PolicyLocked, "Fallback locked"));
        Assert.Equal("Localized CoreTools Helpers Hint", localizer.GetCheckupRuleRemediation("health.core-tools", CheckupSeverity.Warning, "Fallback helpers hint"));
        Assert.Equal("Localized CoreTools Error Hint", localizer.GetCheckupRuleRemediation("health.core-tools", CheckupSeverity.Error, "Fallback core error hint"));
        Assert.Equal("Localized Aria2 Hint", localizer.GetCheckupRuleRemediation("baseline.aria2", CheckupSeverity.Warning, "Fallback Aria2 hint"));
        Assert.Equal("Fallback LongPaths hint", localizer.GetCheckupRuleRemediation("baseline.long-paths", CheckupSeverity.Warning, "Fallback LongPaths hint"));
        Assert.Equal("Unknown hint", localizer.GetCheckupRuleRemediation("custom.unknown", CheckupSeverity.Error, "Unknown hint"));
        Assert.Null(localizer.GetCheckupRuleRemediation("custom.unknown", CheckupSeverity.Error, null));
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
            "scoop install pkg --proxy http://alice:secretpw@127.0.0.1:7890",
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
        Assert.NotNull(drawer.ActiveCommandLine);
        Assert.DoesNotContain("secretpw", drawer.ActiveCommandLine, StringComparison.Ordinal);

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
        Assert.Equal(1, drawer.HistoryCount);
        var firstHistory = Assert.Single(drawer.RecentTasks);
        Assert.Equal("Install Test Package", firstHistory.Title);
        Assert.DoesNotContain("\x1B", drawer.LogEntries[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secretpw", drawer.LogEntries[0].Text, StringComparison.Ordinal);

        drawer.CopyLogsCommand.Execute(null);
        Assert.NotNull(clipboard.LastCopiedText);
        Assert.DoesNotContain("secretpw", clipboard.LastCopiedText, StringComparison.Ordinal);

        drawer.ToggleExpandedCommand.Execute(null);
        Assert.False(drawer.IsExpanded);
        drawer.ToggleExpandedCommand.Execute(null);
        Assert.True(drawer.IsExpanded);
        Assert.True(drawer.IsVisible);
        drawer.CloseDrawerCommand.Execute(null);
        Assert.False(drawer.IsExpanded);
        Assert.False(drawer.IsVisible);

        // ToggleDrawerVisibility opens and collapses the console cleanly while idle.
        drawer.ToggleDrawerVisibilityCommand.Execute(null);
        Assert.True(drawer.IsVisible);
        Assert.True(drawer.IsExpanded);
        drawer.ToggleDrawerVisibilityCommand.Execute(null);
        Assert.False(drawer.IsVisible);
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

        // History retains at most MaxHistoryEntries (5) and SelectHistoryTask replays logs and command line.
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            await drawer.RunTaskAsync(
                $"Task-{idx}",
                $"scoop status --step {idx}",
                (onLine, _) =>
                {
                    onLine(new ProcessOutputLine($"output-{idx}", IsStandardError: false));
                    return Task.FromResult(WinRackResult.Ok());
                },
                ct);
        }

        Assert.Equal(TaskDrawerViewModel.MaxHistoryEntries, drawer.HistoryCount);
        Assert.Equal("Task-3", drawer.RecentTasks[0].Title);

        var older = drawer.RecentTasks[^1];
        drawer.SelectHistoryTaskCommand.Execute(older);
        Assert.Equal(older.Title, drawer.TaskTitle);
        Assert.Equal(older.CommandLine, drawer.ActiveCommandLine);
        Assert.Equal(older.Logs.Count, drawer.LineCount);
    }

    [Fact]
    public async Task TaskDrawerViewModelRecoversFromInitialDispatchFaultOperationThrowAndSlowCancelShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var clipboard = new FakeClipboardService();

        var faultingDispatcher = new FaultingUiDispatcher(call => call == 1
            ? new InvalidOperationException("UI queue rejected initial dispatch")
            : null);
        using var faultDrawer = new TaskDrawerViewModel(faultingDispatcher, clipboard, localizer, sandbox.TimeProvider);

        await Assert.ThrowsAsync<InvalidOperationException>(() => faultDrawer.RunTaskAsync(
            "Initial Dispatch Fault",
            (_, _) => Task.FromResult(WinRackResult.Ok()),
            ct));

        // Slot must be released after initial UI dispatch failure so subsequent tasks execute cleanly.
        var recoveredResult = await faultDrawer.RunTaskAsync(
            "Recovered Task",
            (_, _) => Task.FromResult(WinRackResult.Ok()),
            ct);
        Assert.True(recoveredResult.IsSuccess);
        Assert.False(faultDrawer.IsRunning);

        var inlineDispatcher = new InlineUiDispatcher();
        using var drawer = new TaskDrawerViewModel(inlineDispatcher, clipboard, localizer, sandbox.TimeProvider);

        await Assert.ThrowsAsync<InvalidOperationException>(() => drawer.RunTaskAsync(
            "Exploding Task",
            (_, _) => throw new InvalidOperationException("Failed with https://alice:topsecret99@mirror.local"),
            ct));

        Assert.False(drawer.IsRunning);
        Assert.Equal(TaskExecutionState.Failed, drawer.State);
        Assert.DoesNotContain("topsecret99", drawer.StatusMessage, StringComparison.Ordinal);

        // Slow cancellation callback must stay bounded within CancelAndWaitForShutdownAsync timeout budget.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowTask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelCallbackStarted = new ManualResetEventSlim(false);
        using var releaseCancelCallback = new ManualResetEventSlim(false);
        Task<WinRackResult>? slowTask = null;
        try
        {
            slowTask = drawer.RunTaskAsync(
                "Slow Cancel Callback Task",
                async (_, taskCt) =>
                {
                    using var registration = taskCt.Register(() =>
                    {
                        cancelCallbackStarted.Set();
                        releaseCancelCallback.Wait(CancellationToken.None);
                    });
                    started.TrySetResult();
                    await releaseSlowTask.Task;
                    return WinRackResult.Ok();
                },
                ct);

            await started.Task.WaitAsync(ct);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var drained = await drawer.CancelAndWaitForShutdownAsync(TimeSpan.FromMilliseconds(60));
            sw.Stop();
            Assert.False(drained);
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(900), $"Shutdown wait took {sw.ElapsedMilliseconds} ms.");
            Assert.True(cancelCallbackStarted.Wait(TimeSpan.FromSeconds(2), ct));
        }
        finally
        {
            releaseCancelCallback.Set();
            releaseSlowTask.TrySetResult();
            if (slowTask is not null)
            {
                _ = await slowTask;
            }
        }

        Assert.False(drawer.IsRunning);

        // Throwing cancellation callback must still check task drain and return true once operation completes.
        var throwingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var throwingTask = drawer.RunTaskAsync(
            "Throwing Cancel Callback Task",
            async (_, taskCt) =>
            {
                using var registration = taskCt.Register(() => throw new InvalidOperationException("callback boom"));
                throwingStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, taskCt);
                return WinRackResult.Ok();
            },
            ct);
        await throwingStarted.Task.WaitAsync(ct);
        var faultedCallbackDrained = await drawer.CancelAndWaitForShutdownAsync(TimeSpan.FromMilliseconds(300));
        Assert.True(faultedCallbackDrained);
        var throwingOutcome = await throwingTask;
        Assert.True(throwingOutcome.IsFailure);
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
            dispatcher,
            sandbox.WorkspaceStore);

        await shell.InitializeAsync(ct);
        Assert.True(shell.IsInitialized);
        Assert.True(shell.HasCorruptSettingsWarning);
        Assert.False(string.IsNullOrWhiteSpace(shell.StatusBannerMessage));
        Assert.Equal(AppPageKey.Overview, navigation.CurrentPage);

        // Deep-link navigation forwards payload cleanly.
        var proxyNav = new SettingsNavigationRequest("proxy");
        Assert.True(shell.NavigateTo(AppPageKey.Settings, proxyNav));
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
        Assert.Same(proxyNav, navigation.CurrentParameter);

        shell.ToggleTaskDrawerCommand.Execute(null);
        Assert.True(drawer.IsVisible);
        Assert.True(drawer.IsExpanded);

        shell.DismissStatusBannerCommand.Execute(null);
        Assert.False(shell.HasCorruptSettingsWarning);
        Assert.Null(shell.StatusBannerMessage);

        shell.NavigateToCommand.Execute(AppPageKey.Sdks);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);
        Assert.Null(navigation.CurrentParameter);
        Assert.Equal(AppPageKey.Sdks, shell.SelectedPage);

        shell.NavigateToCommand.Execute(AppPageKey.AiCli);
        Assert.Equal(AppPageKey.AiCli, navigation.CurrentPage);
        Assert.Null(navigation.CurrentParameter);
        Assert.Equal(AppPageKey.AiCli, shell.SelectedPage);

        var placeholderRequest = new PlaceholderNavigationRequest("Sdks", "Phase 3");
        Assert.True(navigation.NavigateTo(AppPageKey.Placeholder, placeholderRequest));
        Assert.Equal(AppPageKey.Sdks, shell.SelectedPage);

        var placeholderVm = new PlaceholderPageViewModel(placeholderRequest.FeatureDomainKey, placeholderRequest.TargetPhaseLabel, localization);
        Assert.Equal("SDK Manager", placeholderVm.Title);
        Assert.Equal("Target: Phase 3", placeholderVm.BadgeText);
        Assert.Contains("Phase 3", placeholderVm.Description, StringComparison.Ordinal);

        shell.SelectedPage = AppPageKey.Run;
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);
        Assert.Null(navigation.CurrentParameter);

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
    public void MainShellViewModelRestoresSelectedPageWhenNavigationFails()
    {
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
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

        shell.NavigateToCommand.Execute(AppPageKey.Settings);
        Assert.Equal(AppPageKey.Settings, shell.SelectedPage);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);

        navigation.NextNavigateResult = false;
        shell.SelectedPage = AppPageKey.Apps;

        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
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
        var executor = sandbox.ScoopCommandExecutor;

        using var installedVm = new AppsInstalledViewModel(
            sandbox.WorkspaceStore,
            executor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            static () => false);
        using var elevatedInstalledVm = new AppsInstalledViewModel(
            sandbox.WorkspaceStore,
            executor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            static () => true);
        using var exploreVm = new AppsExploreViewModel(sandbox.WorkspaceStore, executor, sandbox.SettingsStore, drawer, dialog, shellLauncher, localizer, dispatcher);
        using var bucketsVm = new AppsBucketsViewModel(sandbox.WorkspaceStore, executor, sandbox.SettingsStore, drawer, dialog, localizer, dispatcher);

        await installedVm.RefreshCommand.ExecuteAsync(null);

        // Installed VM verifies User + Global scoping, NotesExtractor substitution, URL/path guards, and commands.
        Assert.Equal(2, installedVm.FilteredApps.Count);
        installedVm.ScopeFilter = ScoopScopeFilter.User;
        var userApp = Assert.Single(installedVm.FilteredApps);
        Assert.Equal("ripgrep", userApp.Name);
        installedVm.SelectedApp = userApp;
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

        // Non-elevated Global bulk update must fail closed without invoking Scoop; elevated runs explicit per-app target.
        var beforeNonElevatedGlobalCount = sandbox.ReadCapturedScoopCommands().Count;
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Equal(beforeNonElevatedGlobalCount, sandbox.ReadCapturedScoopCommands().Count);
        Assert.NotNull(installedVm.ErrorBanner);

        elevatedInstalledVm.ScopeFilter = ScoopScopeFilter.Global;
        await elevatedInstalledVm.UpdateAllAppsCommand.ExecuteAsync(null);
        var afterElevatedGlobal = sandbox.ReadCapturedScoopCommands();
        Assert.Contains(afterElevatedGlobal, c => c == $"{sandbox.ScoopUserRoot}|update git --global");
        Assert.DoesNotContain(afterElevatedGlobal, static c => c.EndsWith("|update * --global", StringComparison.Ordinal));

        // Non-elevated All asks user-only confirmation; declined runs nothing, confirmed runs user-only 'update *'.
        installedVm.ScopeFilter = ScoopScopeFilter.All;
        dialog.NextConfirmationResult = false;
        var beforeDeclinedAllCount = sandbox.ReadCapturedScoopCommands().Count;
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Equal(beforeDeclinedAllCount, sandbox.ReadCapturedScoopCommands().Count);

        dialog.NextConfirmationResult = true;
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        var postNonElevatedAll = sandbox.ReadCapturedScoopCommands();
        Assert.Equal(beforeDeclinedAllCount + 1, postNonElevatedAll.Count);
        Assert.Equal($"{sandbox.ScoopUserRoot}|update *", postNonElevatedAll[^1]);

        installedVm.SearchQuery = "regex";
        var filteredApp = Assert.Single(installedVm.FilteredApps);
        installedVm.SearchQuery = string.Empty;

        await installedVm.UpdateAppCommand.ExecuteAsync(filteredApp);
        elevatedInstalledVm.ScopeFilter = ScoopScopeFilter.All;
        var beforeElevatedAllCount = sandbox.ReadCapturedScoopCommands().Count;
        await elevatedInstalledVm.UpdateAllAppsCommand.ExecuteAsync(null);
        var postUpdateAllCommands = sandbox.ReadCapturedScoopCommands().Skip(beforeElevatedAllCount).ToArray();
        Assert.Equal(
            [$"{sandbox.ScoopUserRoot}|update *", $"{sandbox.ScoopUserRoot}|update git --global"],
            postUpdateAllCommands);

        await installedVm.HoldAppCommand.ExecuteAsync(filteredApp);
        await installedVm.UnholdAppCommand.ExecuteAsync(filteredApp);

        dialog.NextConfirmationResult = false;
        var beforeUninstallCount = sandbox.ReadCapturedScoopCommands().Count;
        await installedVm.UninstallAppCommand.ExecuteAsync(filteredApp);
        Assert.Equal(beforeUninstallCount, sandbox.ReadCapturedScoopCommands().Count);

        dialog.NextConfirmationResult = true;
        await installedVm.UninstallAppCommand.ExecuteAsync(filteredApp);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|uninstall ripgrep");

        // Explore VM verifies catalog search, runtime SDK warning dialog, override bypass, and homepage safety.
        await exploreVm.RefreshCatalogCommand.ExecuteAsync(null);
        Assert.Equal(["main"], exploreVm.AvailableBuckets);
        Assert.Equal(2, exploreVm.SearchResults.Count);

        Assert.True(AppsExploreViewModel.IsManagedRuntimePackage("main/openjdk21"));
        Assert.False(AppsExploreViewModel.IsManagedRuntimePackage("main/ripgrep"));

        var openjdk = exploreVm.SearchResults.Single(e => e.PackageName == "openjdk21");
        dialog.NextConfirmationResult = false;
        var beforeRuntimeInstallCount = sandbox.ReadCapturedScoopCommands().Count;
        await exploreVm.InstallPackageCommand.ExecuteAsync(openjdk);
        Assert.Equal(beforeRuntimeInstallCount, sandbox.ReadCapturedScoopCommands().Count);

        exploreVm.AllowRuntimePackageOverride = true;
        await exploreVm.InstallPackageCommand.ExecuteAsync(openjdk);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|install main/openjdk21");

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
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|bucket rm main");

        // Verify real customScoopRoot propagation and non-zero Scoop exit handling.
        var alternateScoopRoot = await sandbox.CreateAlternateScoopRootAsync("scoop-alt", ct);
        await sandbox.SettingsStore.SaveAsync(
            new WinRackSettings { CustomScoopRoot = alternateScoopRoot },
            recordSnapshot: false,
            cancellationToken: ct);

        // Stale row scanned under ScoopUserRoot must NOT execute against alternateScoopRoot and refreshes UI cleanly.
        var beforeStaleUninstallCount = sandbox.ReadCapturedScoopCommands().Count;
        await installedVm.UninstallAppCommand.ExecuteAsync(filteredApp);
        Assert.Equal(beforeStaleUninstallCount, sandbox.ReadCapturedScoopCommands().Count);
        Assert.NotNull(installedVm.ErrorBanner);

        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{alternateScoopRoot}|update *");

        await sandbox.SettingsStore.SaveAsync(
            new WinRackSettings { CustomScoopRoot = sandbox.ScoopUserRoot },
            recordSnapshot: false,
            cancellationToken: ct);
        await installedVm.RefreshCommand.ExecuteAsync(null);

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
        Assert.Contains(drawer.LogEntries, static e => e.IsError && e.Text.Contains("boom", StringComparison.Ordinal));

        // Verify partial write sequence failure still refreshes workspace when an earlier command succeeded.
        var failGlobalDir = Path.Combine(sandbox.ScoopGlobalRoot, "apps", "failpkg", "current");
        Directory.CreateDirectory(failGlobalDir);
        await File.WriteAllTextAsync(Path.Combine(failGlobalDir, "manifest.json"), """{"version":"1.0.0"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(failGlobalDir, "install.json"), """{"bucket":"main","architecture":"64bit","hold":false}""", ct);
        await elevatedInstalledVm.RefreshCommand.ExecuteAsync(null);

        var partialSequenceRefreshes = 0;
        EventHandler<ScoopWorkspaceSnapshot> onWorkspaceRefreshCounter = (_, _) => Interlocked.Increment(ref partialSequenceRefreshes);
        sandbox.WorkspaceStore.WorkspaceUpdated += onWorkspaceRefreshCounter;
        try
        {
            await elevatedInstalledVm.UpdateAllAppsCommand.ExecuteAsync(null);
        }
        finally
        {
            sandbox.WorkspaceStore.WorkspaceUpdated -= onWorkspaceRefreshCounter;
        }

        Assert.True(partialSequenceRefreshes > 0);
        Assert.NotNull(elevatedInstalledVm.ErrorBanner);

        // Clean up extra global failpkg app before testing missing-scoop.
        Directory.Delete(Path.Combine(sandbox.ScoopGlobalRoot, "apps", "failpkg"), recursive: true);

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
        var blockedCount = sandbox.ReadCapturedScoopCommands().Count;
        await installedVm.UpdateAllAppsCommand.ExecuteAsync(null);
        Assert.Equal(blockedCount, sandbox.ReadCapturedScoopCommands().Count);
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
        localization.SetResource("CheckupRule_LongPaths_Hint", "Enable Windows Long Paths");
        localization.SetResource("Maintenance_ExternalCheckupFailedFormat", "External checkup failed: {0}");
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
                    CanAutoFix: true,
                    RemediationHint: "Enable LongPathsEnabled=1 in registry."),
                new CheckupItemResult(
                    "health.disk-health",
                    CheckupRuleCategory.SystemHealth,
                    "Disk Health",
                    "NTFS ok",
                    CheckupSeverity.Pass,
                    RequiresElevation: false,
                    CanAutoFix: false),
            ],
            [
                new CheckupOutputNotice("defender", CheckupSeverity.Warning, "WARN Windows Defender slows Scoop"),
                new CheckupOutputNotice("scoop-checkup", CheckupSeverity.Warning, "External 'scoop checkup' failed (exit 1)"),
            ],
            PassCount: 1,
            WarningCount: 1,
            ErrorCount: 0,
            DismissedCount: 0);

        var checkupEngine = new StubCheckupEngine { NextRunResult = WinRackResult.Ok(report) };
        var elevationHelper = new StubElevationHelper((req, _) => ValueTask.FromResult(
            WinRackResult.Ok(new ElevatedActionResponse(Success: true))));
        var executor = sandbox.ScoopCommandExecutor;

        var vm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, sandbox.ScoopPathResolver, elevationHelper, drawer, dialog, localizer, dispatcher);

        // Standalone manual Defender exclusion resolves live Scoop root, shows confirmation, and invokes UAC allowlist.
        dialog.NextConfirmationResult = false;
        await vm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.Empty(elevationHelper.Requests);

        dialog.NextConfirmationResult = true;
        await vm.AddDefenderExclusionCommand.ExecuteAsync(null);
        var exclusionReq = Assert.Single(elevationHelper.Requests);
        Assert.Equal(ElevatedActionKind.AddDefenderExclusion, exclusionReq.Kind);
        Assert.Equal(sandbox.ScoopUserRoot, exclusionReq.TargetPath);
        Assert.Null(vm.ErrorBanner);

        // Run checkup, then change customScoopRoot: Defender exclusion must target updated root without stale report cache.
        await vm.RunCheckupCommand.ExecuteAsync(null);
        var altScoopRoot = await sandbox.CreateAlternateScoopRootAsync("scoop-defender-alt", ct);
        await sandbox.SettingsStore.SaveAsync(
            new WinRackSettings { CustomScoopRoot = altScoopRoot },
            recordSnapshot: false,
            cancellationToken: ct);
        await vm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.Equal(2, elevationHelper.Requests.Count);
        Assert.Equal(altScoopRoot, elevationHelper.Requests[^1].TargetPath);
        await sandbox.SettingsStore.SaveAsync(new WinRackSettings(), recordSnapshot: false, cancellationToken: ct);

        // Baseline fix with UAC prompt.
        var longPathItem = Assert.Single(vm.BaselineItems);
        Assert.Equal("Windows Long Paths", longPathItem.Title);
        Assert.Equal("Enable Windows Long Paths", longPathItem.RemediationHint);
        Assert.Contains(vm.ExternalNotices, static n => n.Message == "External checkup failed: (exit 1)");
        Assert.Contains(vm.ExternalNotices, static n => n.Message == "WARN Windows Defender slows Scoop");
        await vm.ApplyRuleFixCommand.ExecuteAsync(longPathItem);
        Assert.Contains("baseline.long-paths", checkupEngine.AppliedFixes);

        // Baseline dismissal toggle + real Scoop cleanup command.
        await vm.ToggleDismissRuleCommand.ExecuteAsync(longPathItem);
        Assert.Contains(("baseline.long-paths", true), checkupEngine.DismissChanges);

        vm.IncludeExternalScoopCheckup = true;
        await vm.CleanupScoopCommand.ExecuteAsync(true);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|cleanup * --cache");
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
        var failedResponseVm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, sandbox.ScoopPathResolver, elevationHelper, drawer, dialog, localizer, dispatcher);
        await failedResponseVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(failedResponseVm.ErrorBanner);

        // Denied / failed UAC elevation surfaces structured error banner cleanly, and missing/uninstalled Scoop root blocks exclusion.
        elevationHelper = new StubElevationHelper((_, _) => ValueTask.FromResult(
            WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.ElevationDenied, "UAC cancelled")));
        var deniedVm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, sandbox.ScoopPathResolver, elevationHelper, drawer, dialog, localizer, dispatcher);
        await deniedVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(deniedVm.ErrorBanner);

        var uninstalledResolver = new ScoopPathResolver(_ => null, sandbox.RootDirectory, sandbox.RootDirectory);
        var missingRootVm = new AppsMaintenanceViewModel(checkupEngine, executor, sandbox.SettingsStore, uninstalledResolver, elevationHelper, drawer, dialog, localizer, dispatcher);
        await missingRootVm.AddDefenderExclusionCommand.ExecuteAsync(null);
        Assert.NotNull(missingRootVm.ErrorBanner);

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

        var preLoadSnapshot = new ChangeSnapshot(
            WinRackSettings.CurrentSchemaVersion,
            "snap-preload-check",
            sandbox.TimeProvider.GetUtcNow(),
            ChangeTrigger.VfoxConfig,
            "Pre-load Scoop/vfox snapshot",
            []);

        Assert.False(vm.HasLoaded);
        Assert.False(vm.CanEditSettings);
        Assert.False(vm.SaveSettingsCommand.CanExecute(null));
        Assert.True(vm.RollbackSnapshotCommand.CanExecute(preLoadSnapshot));
        Assert.False(vm.RollbackSnapshotCommand.CanExecute(null));

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasLoaded);
        Assert.True(vm.CanEditSettings);
        Assert.True(vm.SaveSettingsCommand.CanExecute(null));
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

        // Preloaded corrupt recovery result preserves corrupt-settings warning even when disk now has default settings.
        var recoveredResult = WinRackResult.Ok(new SettingsLoadResult(
            WinRackSettings.CreateDefault(),
            RecoveredFromCorruption: true,
            CorruptBackupPath: Path.Combine(sandbox.PathProvider.DataRoot, "settings.corrupt-startup.bak")));
        using var recoveredShell = new MainShellViewModel(
            new FakeNavigationService(),
            localization,
            new TaskDrawerViewModel(dispatcher, new FakeClipboardService(), localizer, sandbox.TimeProvider),
            sandbox.SettingsStore,
            dispatcher);
        await recoveredShell.InitializeAsync(recoveredResult, ct);
        Assert.True(recoveredShell.HasCorruptSettingsWarning);
        Assert.Contains("settings.corrupt-startup.bak", recoveredShell.StatusBannerMessage, StringComparison.Ordinal);

        // Verify DI registration helper resolves all Shell / Apps / Settings ViewModels without coordinator facades.
        var services = new ServiceCollection();
        services.AddSingleton<IWinRackPathProvider>(sandbox.PathProvider);
        services.AddSingleton<ICrossProcessLockManager>(sandbox.LockManager);
        services.AddSingleton<IChangeJournal>(sandbox.ChangeJournal);
        services.AddSingleton(sandbox.SettingsStore);
        services.AddSingleton(sandbox.ScoopPathResolver);
        services.AddSingleton(sandbox.WorkspaceStore);
        services.AddSingleton(sandbox.ScoopCommandExecutor);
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
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<ChonkyBird.WinRack.Core.Launcher.Registry.IUserPathRegistrar>(sandbox.UserPathRegistrar);
        services.AddSingleton<ChonkyBird.WinRack.Core.Launcher.Registry.IContextMenuRegistrar>(sandbox.ContextMenuRegistrar);
        services.AddSingleton(sandbox.CollisionDetector);
        services.AddSingleton(sandbox.ShortcutFileService);
        services.AddSingleton<ChonkyBird.WinRack.Core.Launcher.Services.IShortcutCatalogService>(sandbox.ShortcutCatalogService);
        services.AddSingleton(sandbox.ShortcutReconciler);
        services.AddWinRackCoreLauncher();
        services.AddWinRackPresentation();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<MainShellViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsInstalledViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsExploreViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsBucketsViewModel>());
        Assert.NotNull(provider.GetRequiredService<AppsMaintenanceViewModel>());
        Assert.NotNull(provider.GetRequiredService<RunViewModel>());
        Assert.NotNull(provider.GetRequiredService<SettingsViewModel>());
    }

    [Fact]
    public async Task SettingsViewModelPreservesDismissedRulesOnSaveAndSurfacesReloadFailureAfterRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var updateChecker = new StubManualUpdateChecker((_, _) => Task.FromResult(
            WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, "unused")));

        var vm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);

        // Concurrent dismissal recorded outside SettingsViewModel must survive preference saves.
        Assert.True((await sandbox.SettingsStore.SetCheckupRuleDismissedAsync("baseline.aria2", true, ct)).IsSuccess);
        vm.SelectedTheme = WinRackTheme.Dark;
        vm.SelectedLanguage = WinRackLanguage.ZhTw;
        await vm.SaveSettingsCommand.ExecuteAsync(null);

        var reloaded = await sandbox.SettingsStore.LoadAsync(ct);
        Assert.True(reloaded.TryGetSuccess(out var loadedAfterSave));
        Assert.Equal(WinRackTheme.Dark, loadedAfterSave.Settings.Theme);
        Assert.Equal(WinRackLanguage.ZhTw, loadedAfterSave.Settings.Language);
        Assert.Contains("baseline.aria2", loadedAfterSave.Settings.DismissedCheckupRuleIds);

        // Rollback restoring an unsupported schemaVersion surfaces reload failure instead of claiming success.
        const string futureJson = """{"schemaVersion":99}""";
        const string validJson = """{"schemaVersion":1,"theme":"light"}""";
        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await sandbox.ChangeJournal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Future schema backup",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    sandbox.PathProvider.SettingsFilePath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: true,
                    PreviousContent: futureJson,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(futureJson),
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(validJson)),
            ],
            "snap-future",
            ct)).IsSuccess);

        await File.WriteAllTextAsync(sandbox.PathProvider.SettingsFilePath, validJson, ct);
        Assert.True((await sandbox.ChangeJournal.FinalizePostChangeStateAsync("snap-future", ct)).IsSuccess);
        await vm.RefreshSnapshotsCommand.ExecuteAsync(null);

        var futureSnapshot = vm.Snapshots.Single(static s => s.SnapshotId == "snap-future");
        await vm.RollbackSnapshotCommand.ExecuteAsync(futureSnapshot);

        Assert.Null(vm.StatusMessage);
        Assert.NotNull(vm.ErrorBanner);

        // Partial rollback failure (entry 1 succeeds on settings.json, entry 2 fails on locked file) reconciles UI state.
        const string darkJson = """{"schemaVersion":1,"theme":"dark","language":"zh-TW"}""";
        const string lightJson = """{"schemaVersion":1,"theme":"light","language":"en-US"}""";
        const string extraBefore = "{\"extra\":1}";
        const string extraAfter = "{\"extra\":2}";
        var extraFile = Path.Combine(sandbox.PathProvider.DataRoot, "rollback-extra.json");
        await File.WriteAllTextAsync(sandbox.PathProvider.SettingsFilePath, darkJson, ct);
        await File.WriteAllTextAsync(extraFile, extraAfter, ct);
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(WinRackTheme.Dark, vm.SelectedTheme);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await sandbox.ChangeJournal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Partial failure test",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    extraFile,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: true,
                    PreviousContent: extraBefore,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(extraBefore),
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(extraAfter)),
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    sandbox.PathProvider.SettingsFilePath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: true,
                    PreviousContent: lightJson,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(lightJson),
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(darkJson)),
            ],
            "snap-partial",
            ct)).IsSuccess);
        await vm.RefreshSnapshotsCommand.ExecuteAsync(null);
        var partialSnapshot = vm.Snapshots.Single(static s => s.SnapshotId == "snap-partial");

        await using (new FileStream(extraFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await vm.RollbackSnapshotCommand.ExecuteAsync(partialSnapshot);
        }

        Assert.Null(vm.StatusMessage);
        Assert.NotNull(vm.ErrorBanner);
        Assert.Equal(WinRackTheme.Light, vm.SelectedTheme);
    }

    [Fact]
    public async Task SettingsViewModelLoadShouldIgnoreUiDispatcherShutdownExceptionInFinally()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new FaultingUiDispatcher(static callNumber =>
            callNumber == 3 ? new InvalidOperationException("Dispatcher shutting down.") : null);
        var updateChecker = new StubManualUpdateChecker((_, _) => Task.FromResult(
            WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, "unused")));

        var vm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            new FakeDialogService(),
            new FakeShellLauncher(),
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
    }

    [Fact]
    public async Task TaskDrawerTracksExternalWriteOperationsAndCancelsOnShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        Assert.False(drawer.HasActiveBlockingOperation);

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writeReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeScope = drawer.TrackWriteOperation(writeCts);
        Assert.True(drawer.HasActiveBlockingOperation);

        var releaseTask = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, writeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    writeScope.Dispose();
                    writeReleased.TrySetResult();
                }
            },
            ct);

        var drained = await drawer.CancelAndWaitForShutdownAsync(TimeSpan.FromSeconds(2));
        await releaseTask.WaitAsync(ct);
        await writeReleased.Task.WaitAsync(ct);

        Assert.True(drained);
        Assert.False(drawer.HasActiveBlockingOperation);
    }
}
