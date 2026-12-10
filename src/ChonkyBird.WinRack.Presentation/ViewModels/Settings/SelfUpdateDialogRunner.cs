using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Settings;

/// <summary>
/// Shared helper orchestrating the P2 detached single-shot GUI self-update confirmation dialog,
/// detached updater launch, and graceful host shutdown trigger across Apps, Overview, and Settings ViewModels.
/// </summary>
internal static class SelfUpdateDialogRunner
{
    public static async Task<bool> TryPromptAndLaunchAsync(
        IDetachedSelfUpdateLauncher selfUpdateLauncher,
        IDialogService dialogService,
        TaskDrawerViewModel? taskDrawer,
        IAppLifetimeService? appLifetimeService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        Action<string?> setErrorBanner,
        string? currentVersion,
        string? latestVersion,
        DetachedSelfUpdateEligibility? cachedEligibility,
        string? currentExecutablePath,
        CancellationToken cancellationToken)
    {
        var eligibility = cachedEligibility;
        if (eligibility is null || !eligibility.IsEligible || string.IsNullOrWhiteSpace(eligibility.RelaunchExecutablePath))
        {
            var eligResult = await selfUpdateLauncher
                .CheckEligibilityAsync(currentExecutablePath, cancellationToken)
                .ConfigureAwait(false);
            if (!eligResult.TryGetSuccess(out var resolved))
            {
                eligResult.TryGetFailure(out var eligFailure);
                await uiDispatcher.EnqueueAsync(() => setErrorBanner(errorCodeLocalizer.FormatFailure(eligFailure)))
                    .ConfigureAwait(false);
                return false;
            }

            eligibility = resolved;
        }

        if (!eligibility.IsEligible || string.IsNullOrWhiteSpace(eligibility.RelaunchExecutablePath))
        {
            var reason = string.IsNullOrWhiteSpace(eligibility.Reason)
                ? errorCodeLocalizer.Localization.GetStringOrFallback(
                    "SelfUpdate_NotEligible",
                    "This WinRack instance is not managed by Scoop. Download the latest release from GitHub instead.")
                : eligibility.Reason;
            await uiDispatcher.EnqueueAsync(() => setErrorBanner(reason)).ConfigureAwait(false);
            return false;
        }

        var normalizedCurrentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "1.0.0" : currentVersion.Trim();
        var dialogVm = new SelfUpdateDialogViewModel(
            currentVersion: normalizedCurrentVersion,
            latestVersion: latestVersion,
            relaunchExecutablePath: eligibility.RelaunchExecutablePath,
            isGlobalScope: eligibility.IsGlobalScope,
            hasActiveBlockingTasks: taskDrawer?.HasActiveBlockingOperation ?? false);

        var confirmed = await dialogService
            .ShowCustomDialogAsync<bool>(dialogVm, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed || !dialogVm.CanConfirmSelfUpdate)
        {
            return false;
        }

        if (taskDrawer?.HasActiveBlockingOperation == true)
        {
            var blockingMessage = errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_SelfUpdate_BlockingTasksError",
                "Finish or cancel active background tasks before starting WinRack self-update.");
            await uiDispatcher.EnqueueAsync(() => setErrorBanner(blockingMessage)).ConfigureAwait(false);
            return false;
        }

        var launchOptions = new DetachedSelfUpdateOptions(
            ParentProcessId: Environment.ProcessId,
            WaitForParentTimeoutSeconds: dialogVm.WaitForParentTimeoutSeconds,
            RelaunchAfterUpdate: dialogVm.RelaunchAfterUpdate,
            CurrentExecutablePath: currentExecutablePath);

        var launchResult = await selfUpdateLauncher
            .LaunchDetachedSelfUpdateAsync(launchOptions, cancellationToken)
            .ConfigureAwait(false);
        if (!launchResult.TryGetSuccess(out _))
        {
            launchResult.TryGetFailure(out var launchFailure);
            await uiDispatcher.EnqueueAsync(() => setErrorBanner(errorCodeLocalizer.FormatFailure(launchFailure)))
                .ConfigureAwait(false);
            return false;
        }

        await uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            setErrorBanner(null);
            appLifetimeService?.RequestGracefulExitForSelfUpdate();
        }).ConfigureAwait(false);

        return true;
    }
}
