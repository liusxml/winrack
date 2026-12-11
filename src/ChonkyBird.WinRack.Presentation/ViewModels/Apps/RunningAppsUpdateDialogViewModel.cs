using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// Tracks the interactive P1 update coordination lifecycle for a single occupied Scoop application.
/// </summary>
public enum OccupiedAppUpdateStage
{
    /// <summary>
    /// Awaiting user action to gracefully close and update (or skip).
    /// </summary>
    Pending = 0,

    /// <summary>
    /// Graceful close, Scoop update, or relaunch is currently executing.
    /// </summary>
    Working = 1,

    /// <summary>
    /// Graceful close timed out and requires explicit secondary user confirmation before force-terminating.
    /// </summary>
    AwaitingForceKillConfirmation = 2,

    /// <summary>
    /// The occupied application was updated cleanly (and relaunched if requested).
    /// </summary>
    Succeeded = 3,

    /// <summary>
    /// The user chose to skip updating this application for now.
    /// </summary>
    Skipped = 4,

    /// <summary>
    /// Updating failed due to an error or remaining non-terminable processes.
    /// </summary>
    Failed = 5,
}

/// <summary>
/// Represents one occupied Scoop application row inside <see cref="RunningAppsUpdateDialogViewModel"/>.
/// </summary>
public sealed partial class OccupiedAppUpdateItemViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of <see cref="OccupiedAppUpdateItemViewModel"/>.
    /// </summary>
    /// <param name="occupancy">Detected process occupancy metadata.</param>
    /// <param name="currentVersion">Currently installed Scoop package version, if known.</param>
    /// <param name="latestVersion">Latest available catalog version, if known.</param>
    /// <param name="localization">Host UI localization provider.</param>
    public OccupiedAppUpdateItemViewModel(
        RunningAppOccupancy occupancy,
        string? currentVersion,
        string? latestVersion,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(occupancy);
        ArgumentNullException.ThrowIfNull(localization);

        Occupancy = occupancy;
        AppName = occupancy.AppName;
        IsGlobalScope = occupancy.IsGlobalScope;
        HasElevatedOrInaccessible = occupancy.HasElevatedOrInaccessible;
        HasInteractiveShellOrTerminal = occupancy.HasInteractiveShellOrTerminal;
        VersionTransition = BuildVersionTransition(currentVersion, latestVersion);
        ProcessesSummary = BuildProcessesSummary(occupancy.Processes);
        ManualCloseGuidance = BuildManualCloseGuidance(occupancy, localization);
        RelaunchAfterUpdate = CanAutoClose;
        IsDialogBusy = false;
        Stage = OccupiedAppUpdateStage.Pending;
        StatusDetail = null;
    }

    /// <summary>
    /// Gets the underlying process occupancy snapshot for this application.
    /// </summary>
    public RunningAppOccupancy Occupancy { get; }

    /// <summary>
    /// Gets the Scoop application name.
    /// </summary>
    public string AppName { get; }

    /// <summary>
    /// Gets a value indicating whether the application is installed in Scoop's global scope.
    /// </summary>
    public bool IsGlobalScope { get; }

    /// <summary>
    /// Gets a value indicating whether any occupying process is elevated or inaccessible.
    /// </summary>
    public bool HasElevatedOrInaccessible { get; }

    /// <summary>
    /// Gets a value indicating whether any occupying process is an interactive shell or terminal host.
    /// </summary>
    public bool HasInteractiveShellOrTerminal { get; }

    /// <summary>
    /// Gets a value indicating whether WinRack may attempt graceful close (and optional secondary-confirmed termination).
    /// </summary>
    public bool CanAutoClose => !HasElevatedOrInaccessible && !HasInteractiveShellOrTerminal;

    /// <summary>
    /// Gets a value indicating whether the user must close the process manually before updating.
    /// </summary>
    public bool RequiresManualClose => !CanAutoClose;

    /// <summary>
    /// Gets the formatted version transition label (for example <c>1.0.0 → 1.1.0</c>).
    /// </summary>
    public string VersionTransition { get; }

    /// <summary>
    /// Gets a concise single-line summary of detected occupying processes and PIDs.
    /// </summary>
    public string ProcessesSummary { get; }

    /// <summary>
    /// Gets localized safety guidance when automatic close is disabled for elevated or interactive shell processes.
    /// </summary>
    public string? ManualCloseGuidance { get; }

    /// <summary>
    /// Gets or sets whether WinRack should relaunch the application via its <c>current</c> junction after updating.
    /// </summary>
    [ObservableProperty]
    public partial bool RelaunchAfterUpdate { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the parent dialog is currently executing an operation on any item.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGracefulUpdateActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsForceKillActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsSkipActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsRelaunchOptionEnabled))]
    public partial bool IsDialogBusy { get; set; }

    /// <summary>
    /// Gets or sets the current coordination stage for this application.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    [NotifyPropertyChangedFor(nameof(IsAwaitingForceKill))]
    [NotifyPropertyChangedFor(nameof(IsSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsSkipped))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(CanStartGracefulUpdate))]
    [NotifyPropertyChangedFor(nameof(CanConfirmForceKill))]
    [NotifyPropertyChangedFor(nameof(CanSkip))]
    [NotifyPropertyChangedFor(nameof(IsGracefulUpdateActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsForceKillActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsSkipActionEnabled))]
    [NotifyPropertyChangedFor(nameof(IsRelaunchOptionEnabled))]
    public partial OccupiedAppUpdateStage Stage { get; set; }

    /// <summary>
    /// Gets or sets a concise localized status or failure detail for this row.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusDetail { get; set; }

    /// <summary>
    /// Gets a value indicating whether this item is awaiting action.
    /// </summary>
    public bool IsPending => Stage == OccupiedAppUpdateStage.Pending;

    /// <summary>
    /// Gets a value indicating whether this item is actively closing or updating.
    /// </summary>
    public bool IsWorking => Stage == OccupiedAppUpdateStage.Working;

    /// <summary>
    /// Gets a value indicating whether graceful close timed out and explicit secondary force-kill confirmation is shown.
    /// </summary>
    public bool IsAwaitingForceKill => Stage == OccupiedAppUpdateStage.AwaitingForceKillConfirmation;

    /// <summary>
    /// Gets a value indicating whether this application updated cleanly.
    /// </summary>
    public bool IsSucceeded => Stage == OccupiedAppUpdateStage.Succeeded;

    /// <summary>
    /// Gets a value indicating whether this application was skipped by the user.
    /// </summary>
    public bool IsSkipped => Stage == OccupiedAppUpdateStage.Skipped;

    /// <summary>
    /// Gets a value indicating whether updating this application failed.
    /// </summary>
    public bool IsFailed => Stage == OccupiedAppUpdateStage.Failed;

    /// <summary>
    /// Gets a value indicating whether the graceful close and update action is currently enabled.
    /// </summary>
    public bool CanStartGracefulUpdate => CanAutoClose && Stage is OccupiedAppUpdateStage.Pending or OccupiedAppUpdateStage.Failed;

    /// <summary>
    /// Gets a value indicating whether explicit secondary-confirmed force termination is currently enabled.
    /// </summary>
    public bool CanConfirmForceKill => CanAutoClose && Stage == OccupiedAppUpdateStage.AwaitingForceKillConfirmation;

    /// <summary>
    /// Gets a value indicating whether this item can currently be skipped.
    /// </summary>
    public bool CanSkip => Stage is OccupiedAppUpdateStage.Pending or OccupiedAppUpdateStage.AwaitingForceKillConfirmation or OccupiedAppUpdateStage.Failed;

    /// <summary>
    /// Gets a value indicating whether the graceful close and update button is interactive, accounting for dialog-wide busy state.
    /// </summary>
    public bool IsGracefulUpdateActionEnabled => !IsDialogBusy && CanStartGracefulUpdate;

    /// <summary>
    /// Gets a value indicating whether the secondary force-termination button is interactive, accounting for dialog-wide busy state.
    /// </summary>
    public bool IsForceKillActionEnabled => !IsDialogBusy && CanConfirmForceKill;

    /// <summary>
    /// Gets a value indicating whether the skip button is interactive, accounting for dialog-wide busy state.
    /// </summary>
    public bool IsSkipActionEnabled => !IsDialogBusy && CanSkip;

    /// <summary>
    /// Gets a value indicating whether the post-update relaunch checkbox is interactive, accounting for dialog-wide busy state.
    /// </summary>
    public bool IsRelaunchOptionEnabled => !IsDialogBusy && !IsWorking;

    private static string BuildVersionTransition(string? currentVersion, string? latestVersion)
    {
        if (!string.IsNullOrWhiteSpace(currentVersion) && !string.IsNullOrWhiteSpace(latestVersion))
        {
            return $"{currentVersion} → {latestVersion}";
        }

        return currentVersion ?? latestVersion ?? string.Empty;
    }

    private static string BuildProcessesSummary(IReadOnlyList<RunningAppProcessMatch> processes)
    {
        if (processes.Count == 0)
        {
            return string.Empty;
        }

        var first = processes[0];
        if (processes.Count == 1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} (PID {1})", first.ExecutableName, first.ProcessId);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} (PID {1}) +{2}",
            first.ExecutableName,
            first.ProcessId,
            processes.Count - 1);
    }

    private static string? BuildManualCloseGuidance(RunningAppOccupancy occupancy, ILocalizationService localization)
    {
        if (occupancy.HasInteractiveShellOrTerminal)
        {
            return localization.GetStringOrFallback(
                "Dialog_RunningUpdate_ShellProtected",
                "Interactive terminal or shell detected. Automatic close is disabled to protect active sessions; save your work and close it manually before updating.");
        }

        if (occupancy.HasElevatedOrInaccessible)
        {
            return localization.GetStringOrFallback(
                "Dialog_RunningUpdate_ElevatedProtected",
                "Elevated or inaccessible process detected. Close it manually with appropriate privileges before updating.");
        }

        return null;
    }
}

/// <summary>
/// ViewModel backing the P1 running-application update dialog, presenting already-updated idle apps and
/// allowing per-app graceful close, optional secondary-confirmed termination, Scoop update, and relaunch.
/// </summary>
public sealed partial class RunningAppsUpdateDialogViewModel : ObservableObject
{
    private readonly IAppUpdateCoordinator _updateCoordinator;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Action<ProcessOutputLine>? _onOutputLine;

    /// <summary>
    /// Initializes a new instance of <see cref="RunningAppsUpdateDialogViewModel"/>.
    /// </summary>
    /// <param name="updateCoordinator">GUI-only P1 update coordinator service.</param>
    /// <param name="safeUpdatedApps">Unoccupied apps already updated before opening this dialog.</param>
    /// <param name="occupiedItems">Occupied apps requiring user-approved coordination.</param>
    /// <param name="containsWinRackSelf">Whether <c>winrack</c> itself was separated out for P2 detached self-update.</param>
    /// <param name="errorCodeLocalizer">Localized error and resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="onOutputLine">Optional streaming output sink (for example the shared task console drawer).</param>
    public RunningAppsUpdateDialogViewModel(
        IAppUpdateCoordinator updateCoordinator,
        IReadOnlyList<string> safeUpdatedApps,
        IReadOnlyList<OccupiedAppUpdateItemViewModel> occupiedItems,
        bool containsWinRackSelf,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        Action<ProcessOutputLine>? onOutputLine = null)
    {
        ArgumentNullException.ThrowIfNull(updateCoordinator);
        ArgumentNullException.ThrowIfNull(safeUpdatedApps);
        ArgumentNullException.ThrowIfNull(occupiedItems);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _updateCoordinator = updateCoordinator;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _onOutputLine = onOutputLine;

        SafeUpdatedApps = [.. safeUpdatedApps];
        ContainsWinRackSelf = containsWinRackSelf;
        Items = [.. occupiedItems];
        SafeUpdatedSummary = SafeUpdatedApps.Count > 0
            ? _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_RunningUpdate_SafeUpdatedSummary",
                string.Format(
                    CultureInfo.CurrentCulture,
                    "Updated {0} idle app(s) first: {1}.",
                    SafeUpdatedApps.Count,
                    string.Join(", ", SafeUpdatedApps)),
                SafeUpdatedApps.Count,
                string.Join(", ", SafeUpdatedApps))
            : string.Empty;
        IsBusy = false;
        ErrorBanner = null;
    }

    /// <summary>
    /// Gets the list of idle apps that already updated before this dialog opened.
    /// </summary>
    public IReadOnlyList<string> SafeUpdatedApps { get; }

    /// <summary>
    /// Gets a value indicating whether at least one idle app was already updated before opening this dialog.
    /// </summary>
    public bool HasSafeUpdatedApps => SafeUpdatedApps.Count > 0;

    /// <summary>
    /// Gets a localized summary banner listing the idle apps updated prior to this dialog.
    /// </summary>
    public string SafeUpdatedSummary { get; }

    /// <summary>
    /// Gets a value indicating whether <c>winrack</c> itself was skipped in the batch for P2 detached self-update.
    /// </summary>
    public bool ContainsWinRackSelf { get; }

    /// <summary>
    /// Gets the occupied applications requiring per-app coordination.
    /// </summary>
    public ObservableCollection<OccupiedAppUpdateItemViewModel> Items { get; }

    /// <summary>
    /// Gets a value indicating whether any occupied application inside this dialog completed updating cleanly.
    /// </summary>
    public bool AnyAppUpdated => Items.Any(static item => item.Stage == OccupiedAppUpdateStage.Succeeded);

    /// <summary>
    /// Gets a value indicating whether an occupied-app close or update operation is currently executing.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GracefulCloseAndUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ForceTerminateAndUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SkipItemCommand))]
    public partial bool IsBusy { get; set; }

    partial void OnIsBusyChanged(bool value)
    {
        foreach (var item in Items)
        {
            item.IsDialogBusy = value;
        }
    }

    /// <summary>
    /// Gets an optional error message surfaced when coordination returns an unexpected failure.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    [RelayCommand(CanExecute = nameof(CanRunGracefulCloseAndUpdate))]
    private Task GracefulCloseAndUpdateAsync(
        OccupiedAppUpdateItemViewModel? item,
        CancellationToken cancellationToken = default)
        => ExecuteItemUpdateCoreAsync(item, allowGracefulClose: true, allowForceKill: false, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanRunForceTerminateAndUpdate))]
    private Task ForceTerminateAndUpdateAsync(
        OccupiedAppUpdateItemViewModel? item,
        CancellationToken cancellationToken = default)
        => ExecuteItemUpdateCoreAsync(item, allowGracefulClose: false, allowForceKill: true, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanRunSkipItem))]
    private void SkipItem(OccupiedAppUpdateItemViewModel? item)
    {
        if (item is null || IsBusy || !item.CanSkip)
        {
            return;
        }

        item.Stage = OccupiedAppUpdateStage.Skipped;
        item.StatusDetail = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_RunningUpdate_SkippedStatus",
            "Skipped for now.");
        NotifyCommandsCanExecuteChanged();
    }

    private bool CanRunGracefulCloseAndUpdate(OccupiedAppUpdateItemViewModel? item)
        => !IsBusy && item is not null && item.CanStartGracefulUpdate;

    private bool CanRunForceTerminateAndUpdate(OccupiedAppUpdateItemViewModel? item)
        => !IsBusy && item is not null && item.CanConfirmForceKill;

    private bool CanRunSkipItem(OccupiedAppUpdateItemViewModel? item)
        => !IsBusy && item is not null && item.CanSkip;

    private async Task ExecuteItemUpdateCoreAsync(
        OccupiedAppUpdateItemViewModel? item,
        bool allowGracefulClose,
        bool allowForceKill,
        CancellationToken cancellationToken)
    {
        if (item is null || IsBusy || !item.CanAutoClose)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            item.Stage = OccupiedAppUpdateStage.Working;
            item.StatusDetail = allowForceKill
                ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Dialog_RunningUpdate_ForceClosingStatus",
                    "Terminating remaining process and updating...")
                : _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Dialog_RunningUpdate_ClosingStatus",
                    "Requesting graceful close and updating...");
        }).ConfigureAwait(false);

        try
        {
            var request = new OccupiedAppUpdateRequest(
                AppName: item.AppName,
                IsGlobalScope: item.IsGlobalScope,
                AllowGracefulClose: allowGracefulClose,
                AllowForceKillAfterGracefulTimeout: allowForceKill,
                RelaunchAfterUpdate: item.RelaunchAfterUpdate);

            var result = await Task.Run(
                () => _updateCoordinator.CoordinateOccupiedAppUpdateAsync(request, _onOutputLine, cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!result.TryGetSuccess(out var outcome))
                {
                    result.TryGetFailure(out var failure);
                    item.Stage = OccupiedAppUpdateStage.Failed;
                    item.StatusDetail = _errorCodeLocalizer.FormatFailure(failure);
                    ErrorBanner = item.StatusDetail;
                    return;
                }

                if (outcome.UpdateSucceeded)
                {
                    item.Stage = OccupiedAppUpdateStage.Succeeded;
                    item.StatusDetail = !string.IsNullOrWhiteSpace(outcome.RelaunchedExecutablePath)
                        ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Dialog_RunningUpdate_SucceededRelaunched",
                            "Updated and relaunched via current junction.")
                        : _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Dialog_RunningUpdate_Succeeded",
                            "Updated cleanly.");
                    OnPropertyChanged(nameof(AnyAppUpdated));
                    return;
                }

                if (!allowForceKill && outcome.RemainingBlockingProcessIds.Count > 0 && item.CanAutoClose)
                {
                    item.Stage = OccupiedAppUpdateStage.AwaitingForceKillConfirmation;
                    item.StatusDetail = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Dialog_RunningUpdate_GracefulTimeout",
                        "Graceful close timed out (the application may be minimized to the system tray or awaiting save confirmation). Confirm force termination or skip.");
                    return;
                }

                item.Stage = OccupiedAppUpdateStage.Failed;
                item.StatusDetail = outcome.Failure is { } fail
                    ? _errorCodeLocalizer.FormatFailure(fail)
                    : _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Dialog_RunningUpdate_UpdateFailed",
                        "Update did not complete while processes remained active.");
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                IsBusy = false;
                NotifyCommandsCanExecuteChanged();
            }).ConfigureAwait(false);
        }
    }

    private void NotifyCommandsCanExecuteChanged()
    {
        GracefulCloseAndUpdateCommand.NotifyCanExecuteChanged();
        ForceTerminateAndUpdateCommand.NotifyCanExecuteChanged();
        SkipItemCommand.NotifyCanExecuteChanged();
    }
}
