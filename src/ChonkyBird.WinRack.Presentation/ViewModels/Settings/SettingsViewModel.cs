using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Settings;

/// <summary>
/// ViewModel managing application settings (theme, trilingual UI language, custom Scoop root),
/// log folder inspection, zero-startup manual update checks, and multi-version <see cref="IChangeJournal"/> rollback.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IChangeJournal _changeJournal;
    private readonly IManualUpdateChecker _updateChecker;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IDialogService _dialogService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly bool _isInitializing;

    private WinRackLanguage? _startupLanguage;

    /// <summary>
    /// Initializes a new <see cref="SettingsViewModel"/>.
    /// </summary>
    /// <param name="settingsStore">Persistent settings store.</param>
    /// <param name="changeJournal">Snapshot rollback journal.</param>
    /// <param name="updateChecker">Manual GitHub Releases update checker.</param>
    /// <param name="pathProvider">WinRack managed directory provider.</param>
    /// <param name="scoopPathResolver">Scoop root path resolver.</param>
    /// <param name="dialogService">Confirmation and folder picker dialog service.</param>
    /// <param name="shellLauncher">Shell folder and URL launcher.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="appVersion">Installed application semantic version string.</param>
    /// <param name="taskDrawer">Optional shared drawer tracker registering settings writes for window-close protection.</param>
    public SettingsViewModel(
        WinRackSettingsStore settingsStore,
        IChangeJournal changeJournal,
        IManualUpdateChecker updateChecker,
        IWinRackPathProvider pathProvider,
        IScoopPathResolver scoopPathResolver,
        IDialogService dialogService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        string appVersion = "1.0.0",
        TaskDrawerViewModel? taskDrawer = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(changeJournal);
        ArgumentNullException.ThrowIfNull(updateChecker);
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);

        _settingsStore = settingsStore;
        _changeJournal = changeJournal;
        _updateChecker = updateChecker;
        _scoopPathResolver = scoopPathResolver;
        _dialogService = dialogService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _taskDrawer = taskDrawer;

        DataRoot = pathProvider.DataRoot;
        LogsDirectory = pathProvider.LogsDirectory;
        CurrentVersion = appVersion;

        _isInitializing = true;
        SelectedTheme = WinRackTheme.System;
        SelectedLanguage = WinRackLanguage.System;
        CustomScoopRoot = null;
        ResolvedScoopRoot = null;
        ResolvedScoopRootSource = ScoopRootSource.None;
        LanguageRestartNoticeVisible = false;
        LatestUpdate = null;
        UpdateStatusMessage = null;
        StatusMessage = null;
        ErrorBanner = null;
        HasLoaded = false;
        IsBusy = false;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the managed WinRack data root directory path.
    /// </summary>
    public string DataRoot { get; }

    /// <summary>
    /// Gets the managed WinRack logs directory path.
    /// </summary>
    public string LogsDirectory { get; }

    /// <summary>
    /// Gets the current installed WinRack version string.
    /// </summary>
    public string CurrentVersion { get; }

    /// <summary>
    /// Gets the supported UI theme options for UI bindings.
    /// </summary>
    public IReadOnlyList<WinRackTheme> AvailableThemes { get; } =
        [WinRackTheme.System, WinRackTheme.Light, WinRackTheme.Dark];

    /// <summary>
    /// Gets the supported UI language options for UI bindings.
    /// </summary>
    public IReadOnlyList<WinRackLanguage> AvailableLanguages { get; } =
        [WinRackLanguage.System, WinRackLanguage.ZhCn, WinRackLanguage.EnUs, WinRackLanguage.ZhTw];

    /// <summary>
    /// Gets the available rollback snapshots ordered newest-first.
    /// </summary>
    public ObservableCollection<ChangeSnapshot> Snapshots { get; } = [];

    /// <summary>
    /// Gets or sets the selected UI color theme preference.
    /// </summary>
    [ObservableProperty]
    public partial WinRackTheme SelectedTheme { get; set; }

    /// <summary>
    /// Gets or sets the selected UI display language preference.
    /// </summary>
    [ObservableProperty]
    public partial WinRackLanguage SelectedLanguage { get; set; }

    /// <summary>
    /// Gets or sets the optional custom Scoop root override path.
    /// </summary>
    [ObservableProperty]
    public partial string? CustomScoopRoot { get; set; }

    /// <summary>
    /// Gets the resolved Scoop user root currently active for diagnostics display.
    /// </summary>
    [ObservableProperty]
    public partial string? ResolvedScoopRoot { get; set; }

    /// <summary>
    /// Gets the precedence tier that resolved <see cref="ResolvedScoopRoot"/>.
    /// </summary>
    [ObservableProperty]
    public partial ScoopRootSource ResolvedScoopRootSource { get; set; }

    /// <summary>
    /// Gets a value indicating whether changing the language requires restarting the application to take full effect.
    /// </summary>
    [ObservableProperty]
    public partial bool LanguageRestartNoticeVisible { get; set; }

    /// <summary>
    /// Gets the latest manual GitHub update check payload, if executed.
    /// </summary>
    [ObservableProperty]
    public partial UpdateCheckResult? LatestUpdate { get; set; }

    /// <summary>
    /// Gets a localized summary of the latest update check result.
    /// </summary>
    [ObservableProperty]
    public partial string? UpdateStatusMessage { get; set; }

    /// <summary>
    /// Gets a status confirmation message after save or rollback actions.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets an error banner message if validation, saving, update check, or rollback failed.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether a settings I/O, update check, or rollback operation is in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Gets a value indicating whether persisted settings have finished loading at least once.
    /// </summary>
    [ObservableProperty]
    public partial bool HasLoaded { get; set; }

    /// <summary>
    /// Gets a value indicating whether settings controls may edit and save preferences.
    /// </summary>
    public bool CanEditSettings => HasLoaded && !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        if (!_isInitializing)
        {
            NotifyEditableCommandStates();
        }
    }

    partial void OnHasLoadedChanged(bool value)
    {
        if (!_isInitializing)
        {
            NotifyEditableCommandStates();
        }
    }

    private void NotifyEditableCommandStates()
    {
        OnPropertyChanged(nameof(CanEditSettings));
        SaveSettingsCommand.NotifyCanExecuteChanged();
        BrowseCustomScoopRootCommand.NotifyCanExecuteChanged();
        ClearCustomScoopRootCommand.NotifyCanExecuteChanged();
        RollbackSnapshotCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedLanguageChanged(WinRackLanguage value)
    {
        if (_isInitializing)
        {
            return;
        }

        LanguageRestartNoticeVisible = _startupLanguage is { } startup && value != startup;
    }

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            var (settingsResult, snapshotsResult) = await Task.Run(
                async () =>
                {
                    var loadedSettings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
                    var loadedSnapshots = await _changeJournal.ListSnapshotsAsync(cancellationToken).ConfigureAwait(false);
                    return (loadedSettings, loadedSnapshots);
                },
                cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (settingsResult.TryGetSuccess(out var loaded))
                {
                    ApplyLoadedSettings(loaded.Settings);
                }
                else if (settingsResult.TryGetFailure(out var loadFailure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(loadFailure);
                }

                ApplySnapshotsResult(snapshotsResult);
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditSettings))]
    private async Task SaveSettingsAsync(CancellationToken cancellationToken = default)
    {
        var normalizedCustomRoot = string.IsNullOrWhiteSpace(CustomScoopRoot)
            ? null
            : CustomScoopRoot.Trim();

        var candidate = new WinRackSettings
        {
            Theme = SelectedTheme,
            Language = SelectedLanguage,
            CustomScoopRoot = normalizedCustomRoot,
        };

        var scoopResolution = _scoopPathResolver.Resolve(candidate);
        if (normalizedCustomRoot is not null && !scoopResolution.IsSuccess)
        {
            scoopResolution.TryGetFailure(out var pathFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(pathFailure))
                .ConfigureAwait(false);
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var saveResult = await _settingsStore.UpdatePreferencesAsync(
                SelectedTheme,
                SelectedLanguage,
                normalizedCustomRoot,
                sourceSummary: "Update WinRack desktop preferences",
                writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (saveResult.TryGetSuccess(out var saved))
                {
                    ApplyLoadedSettings(saved);
                    StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback("Settings_Saved", "Settings saved.");
                }
                else if (saveResult.TryGetFailure(out var saveFailure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(saveFailure);
                }

                ApplySnapshotsResult(snapshotsResult);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by shutdown confirmation while saving preferences.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditSettings))]
    private async Task BrowseCustomScoopRootAsync(CancellationToken cancellationToken = default)
    {
        var picked = await _dialogService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            CustomScoopRoot = picked;
            ErrorBanner = null;
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEditSettings))]
    private void ClearCustomScoopRoot()
    {
        CustomScoopRoot = null;
        ErrorBanner = null;
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        if (LocalPathGuard.TryNormalizeLocalPath(LogsDirectory, out var safeLogsDir))
        {
            _shellLauncher.RevealInExplorer(safeLogsDir);
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            var result = await _updateChecker.CheckForUpdatesAsync(CurrentVersion, cancellationToken)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!result.TryGetSuccess(out var updateInfo))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                LatestUpdate = updateInfo;
                UpdateStatusMessage = updateInfo.IsUpdateAvailable
                    ? _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Settings_UpdateAvailable",
                        $"New release available: v{updateInfo.LatestVersion} (current: v{updateInfo.CurrentVersion}).",
                        updateInfo.LatestVersion,
                        updateInfo.CurrentVersion)
                    : _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Settings_UpToDate",
                        $"WinRack v{updateInfo.CurrentVersion} is up to date.",
                        updateInfo.CurrentVersion);
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenReleaseUrl()
        => _shellLauncher.TryOpenExternalHttpUri(LatestUpdate?.ReleaseUri.AbsoluteUri);

    [RelayCommand]
    private async Task RefreshSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        var snapshotsResult = await _changeJournal.ListSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() => ApplySnapshotsResult(snapshotsResult)).ConfigureAwait(false);
    }

    private bool CanRollbackSnapshot(ChangeSnapshot? snapshot)
        => !IsBusy && snapshot is not null;

    [RelayCommand(CanExecute = nameof(CanRollbackSnapshot))]
    private async Task RollbackSnapshotAsync(ChangeSnapshot? snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot is null)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var conflictResult = await _changeJournal.CheckRollbackConflictsAsync(snapshot.SnapshotId, cancellationToken)
                .ConfigureAwait(false);
            if (!conflictResult.TryGetSuccess(out var conflicts))
            {
                conflictResult.TryGetFailure(out var conflictFailure);
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(conflictFailure))
                    .ConfigureAwait(false);
                return;
            }

            var hasConflicts = conflicts.Count > 0;
            var confirmTitle = hasConflicts
                ? _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RollbackConflict_Title", "External modifications detected")
                : _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RollbackConfirm_Title", "Confirm configuration rollback");
            var stampText = snapshot.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            var confirmMessage = hasConflicts
                ? _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Dialog_RollbackConflict_Message",
                    $"{conflicts.Count} external change(s) occurred after snapshot '{snapshot.SourceSummary}' ({stampText}). Overwrite and restore anyway?",
                    conflicts.Count,
                    snapshot.SourceSummary,
                    stampText)
                : _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Dialog_RollbackConfirm_Message",
                    $"Restore configuration state captured before '{snapshot.SourceSummary}' ({stampText})?",
                    snapshot.SourceSummary,
                    stampText);

            var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var rollbackResult = await _changeJournal.RollbackAsync(
                snapshot.SnapshotId,
                forceOnConflict: hasConflicts,
                writeCts.Token).ConfigureAwait(false);
            if (rollbackResult.TryGetFailure(out var rollbackFailure))
            {
                // Reconcile UI state best-effort because an earlier snapshot entry may have applied before failure.
                var reconciledResult = await _settingsStore.LoadAsync(writeCts.Token).ConfigureAwait(false);
                var reconciledSnapshots = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    ApplySnapshotsResult(reconciledSnapshots);
                    if (reconciledResult.TryGetSuccess(out var reconciled))
                    {
                        ApplyLoadedSettings(reconciled.Settings);
                    }

                    StatusMessage = null;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(rollbackFailure);
                }).ConfigureAwait(false);
                return;
            }

            var reloadedResult = await _settingsStore.LoadAsync(writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ApplySnapshotsResult(snapshotsResult);
                if (reloadedResult.TryGetSuccess(out var reloaded))
                {
                    ApplyLoadedSettings(reloaded.Settings);
                    StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Settings_RollbackSucceeded",
                        $"Restored snapshot '{snapshot.SourceSummary}'.",
                        snapshot.SourceSummary);
                }
                else if (reloadedResult.TryGetFailure(out var reloadFailure))
                {
                    StatusMessage = null;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(reloadFailure);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly by user-confirmed shutdown mid-rollback.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    private void ApplyLoadedSettings(WinRackSettings settings)
    {
        HasLoaded = true;
        _startupLanguage ??= settings.Language;
        SelectedTheme = settings.Theme;
        SelectedLanguage = settings.Language;
        CustomScoopRoot = settings.CustomScoopRoot;
        LanguageRestartNoticeVisible = _startupLanguage != settings.Language;

        var resolved = _scoopPathResolver.Resolve(settings);
        if (resolved.TryGetSuccess(out var roots))
        {
            ResolvedScoopRoot = roots.UserRoot;
            ResolvedScoopRootSource = roots.UserRootSource;
        }
        else
        {
            ResolvedScoopRoot = null;
            ResolvedScoopRootSource = ScoopRootSource.None;
        }
    }

    private void ApplySnapshotsResult(WinRackResult<IReadOnlyList<ChangeSnapshot>> result)
    {
        if (!result.TryGetSuccess(out var list))
        {
            result.TryGetFailure(out var failure);
            ErrorBanner ??= _errorCodeLocalizer.FormatFailure(failure);
            return;
        }

        Snapshots.Clear();
        foreach (var snapshot in list)
        {
            Snapshots.Add(snapshot);
        }
    }
}
