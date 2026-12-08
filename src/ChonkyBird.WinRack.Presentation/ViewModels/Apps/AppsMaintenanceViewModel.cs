using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// ViewModel driving Scoop environment diagnostics (<see cref="ICheckupEngine"/>),
/// baseline dismissals, Scoop cache cleanup, and the standalone manual Windows Defender exclusion button.
/// </summary>
public sealed partial class AppsMaintenanceViewModel : ObservableObject
{
    private readonly ICheckupEngine _checkupEngine;
    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IElevationHelper _elevationHelper;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;

    /// <summary>
    /// Initializes a new <see cref="AppsMaintenanceViewModel"/>.
    /// </summary>
    /// <param name="checkupEngine">Unified CheckupEngine service.</param>
    /// <param name="commandExecutor">Scoop CLI executor for cleanup actions.</param>
    /// <param name="settingsStore">Settings persistence store providing <c>customScoopRoot</c>.</param>
    /// <param name="scoopPathResolver">Scoop root path resolver for live Defender exclusion targeting.</param>
    /// <param name="elevationHelper">Restricted-ACL UAC elevation service for manual Defender exclusion.</param>
    /// <param name="taskDrawer">Bottom task output drawer ViewModel.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public AppsMaintenanceViewModel(
        ICheckupEngine checkupEngine,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        IElevationHelper elevationHelper,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(elevationHelper);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _checkupEngine = checkupEngine;
        _commandExecutor = commandExecutor;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _elevationHelper = elevationHelper;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;

        IsRunningCheckup = false;
        IncludeExternalScoopCheckup = false;
        PassCount = 0;
        WarningCount = 0;
        ErrorCount = 0;
        DismissedCount = 0;
        StatusMessage = null;
        ErrorBanner = null;
    }

    /// <summary>
    /// Gets the evaluated baseline recommendation rules.
    /// </summary>
    public ObservableCollection<CheckupItemResult> BaselineItems { get; } = [];

    /// <summary>
    /// Gets the evaluated prerequisite system health rules.
    /// </summary>
    public ObservableCollection<CheckupItemResult> SystemHealthItems { get; } = [];

    /// <summary>
    /// Gets optional notices parsed from native <c>scoop checkup</c> output.
    /// </summary>
    public ObservableCollection<CheckupOutputNotice> ExternalNotices { get; } = [];

    /// <summary>
    /// Gets a value indicating whether CheckupEngine evaluation is executing.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunningCheckup { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether native <c>scoop checkup</c> subprocess output should also run.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeExternalScoopCheckup { get; set; }

    /// <summary>
    /// Gets the count of passing rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int PassCount { get; set; }

    /// <summary>
    /// Gets the count of active warning/info/policy-locked rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int WarningCount { get; set; }

    /// <summary>
    /// Gets the count of active error rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int ErrorCount { get; set; }

    /// <summary>
    /// Gets the count of dismissed baseline rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int DismissedCount { get; set; }

    /// <summary>
    /// Gets the status confirmation text from the latest maintenance action.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets an error banner message if a diagnostic, fix, cleanup, or UAC action failed.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    [RelayCommand]
    private async Task RunCheckupAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsRunningCheckup = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        var includeExternal = IncludeExternalScoopCheckup;

        try
        {
            var result = await Task.Run(
                () => _checkupEngine.RunAsync(includeExternal, cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (result.TryGetSuccess(out var report))
                {
                    ApplyReport(report);
                }
                else if (result.TryGetFailure(out var failure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore user-initiated cancellation.
        }
        finally
        {
            try
            {
                await _uiDispatcher.EnqueueAsync(() => IsRunningCheckup = false).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Ignore UI dispatcher rejection during window teardown.
            }
        }
    }

    [RelayCommand]
    private async Task ApplyRuleFixAsync(CheckupItemResult? item, CancellationToken cancellationToken = default)
    {
        if (item is null || !item.CanAutoFix)
        {
            return;
        }

        var localizedTitle = _errorCodeLocalizer.GetCheckupRuleTitle(item.RuleId, item.Title);
        if (item.RequiresElevation)
        {
            var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_CheckupElevation_Title", "Administrator approval required");
            var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_CheckupElevation_Message",
                $"Apply '{localizedTitle}' using Windows UAC elevation?",
                localizedTitle);
            var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }
        }

        var taskTitle = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Task_CheckupFixTitle",
            $"Applying {localizedTitle}",
            localizedTitle);

        var fixResult = await _taskDrawer.RunTaskAsync(
            taskTitle,
            async (_, ct) => await _checkupEngine.ApplyFixAsync(item.RuleId, ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (fixResult.TryGetFailure(out var failure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
            return;
        }

        await _uiDispatcher.EnqueueAsync(() => StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Maintenance_FixApplied",
            $"Applied fix for {localizedTitle}.",
            localizedTitle)).ConfigureAwait(false);

        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ToggleDismissRuleAsync(CheckupItemResult? item, CancellationToken cancellationToken = default)
    {
        if (item is null || item.Category != CheckupRuleCategory.Baseline)
        {
            return;
        }

        var targetDismissed = !item.IsDismissed;
        var result = await _checkupEngine.SetRuleDismissedAsync(item.RuleId, targetDismissed, cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetFailure(out var failure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
            return;
        }

        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CleanupScoopAsync(bool clearCache, CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildCleanupArgs(clearCache: clearCache);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        var title = clearCache
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Task_CleanupCacheTitle", "Cleaning up old app versions and Scoop download cache")
            : _errorCodeLocalizer.Localization.GetStringOrFallback("Task_CleanupAppsTitle", "Cleaning up old Scoop app versions");

        var outcome = await ScoopCommandTaskRunner.RunWriteAsync(
            _taskDrawer,
            _commandExecutor,
            _settingsStore,
            title,
            args,
            cancellationToken).ConfigureAwait(false);

        if (outcome.TryGetFailure(out var cleanupFailure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(cleanupFailure))
                .ConfigureAwait(false);
            return;
        }

        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task AddDefenderExclusionAsync(CancellationToken cancellationToken = default)
    {
        var settingsResult = await ScoopCommandTaskRunner.LoadActiveSettingsAsync(_settingsStore, cancellationToken)
            .ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(settingsFailure))
                .ConfigureAwait(false);
            return;
        }

        var rootResult = _scoopPathResolver.Resolve(settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(rootFailure))
                .ConfigureAwait(false);
            return;
        }

        if (!roots.UserRootExists || !LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeRoot))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Maintenance_DefenderNoScoopRoot",
                "Resolve a valid local Scoop root before requesting a Windows Defender exclusion."))
                .ConfigureAwait(false);
            return;
        }

        var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_DefenderExclusion_Title", "Add Windows Defender Exclusion");
        var message = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Dialog_DefenderExclusion_Message",
            $"Add '{safeRoot}' to Windows Defender exclusions? Malware downloaded into this folder will not be scanned in real time.",
            safeRoot);

        var confirmed = await _dialogService.ShowConfirmationAsync(title, message, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var elevationResult = await _elevationHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: safeRoot),
            cancellationToken).ConfigureAwait(false);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (elevationResult.TryGetFailure(out var elevationFailure))
            {
                ErrorBanner = _errorCodeLocalizer.FormatFailure(elevationFailure);
                return;
            }

            elevationResult.TryGetSuccess(out var response);
            if (response is null || !response.Success)
            {
                var failure = new WinRackFailure(
                    response?.ErrorCode == WinRackErrorCode.None
                        ? WinRackErrorCode.GeneralError
                        : response?.ErrorCode ?? WinRackErrorCode.GeneralError,
                    response?.Detail);
                ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                return;
            }

            ErrorBanner = null;
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Maintenance_DefenderExcluded",
                $"Added Windows Defender exclusion for '{safeRoot}'.",
                safeRoot);
        }).ConfigureAwait(false);
    }

    private void ApplyReport(CheckupReport report)
    {
        BaselineItems.Clear();
        SystemHealthItems.Clear();
        ExternalNotices.Clear();

        foreach (var item in report.Items)
        {
            var localizedTitle = _errorCodeLocalizer.GetCheckupRuleTitle(item.RuleId, item.Title);
            var displayItem = string.Equals(localizedTitle, item.Title, StringComparison.Ordinal)
                ? item
                : item with { Title = localizedTitle };

            if (displayItem.Category == CheckupRuleCategory.Baseline)
            {
                BaselineItems.Add(displayItem);
            }
            else
            {
                SystemHealthItems.Add(displayItem);
            }
        }

        foreach (var notice in report.ExternalCheckupNotices)
        {
            ExternalNotices.Add(notice);
        }

        PassCount = report.PassCount;
        WarningCount = report.WarningCount;
        ErrorCount = report.ErrorCount;
        DismissedCount = report.DismissedCount;
    }
}
