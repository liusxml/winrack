using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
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
    private readonly IContextMenuRegistrar? _contextMenuRegistrar;
    private readonly IUserPathRegistrar? _userPathRegistrar;
    private readonly ISupportBundleExporter? _supportBundleExporter;
    private readonly IFilePickerService? _filePickerService;
    private readonly IUnifiedProxyService? _unifiedProxyService;
    private readonly IDetachedSelfUpdateLauncher? _selfUpdateLauncher;
    private readonly IAppLifetimeService? _appLifetimeService;
    private readonly TimeProvider _timeProvider;
    private readonly string? _appExecutablePath;
    private readonly Func<bool> _isProcessElevated;
    private readonly bool _isInitializing;

    private WinRackLanguage? _startupLanguage;
    private string? _persistedWinRackProxyDisplay;
    private DetachedSelfUpdateEligibility? _selfUpdateEligibility;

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
    /// <param name="contextMenuRegistrar">Optional Explorer classic context menu registrar.</param>
    /// <param name="userPathRegistrar">Optional WinRack <c>run/</c> User <c>PATH</c> registrar.</param>
    /// <param name="appExecutablePath">Optional host <c>WinRack.App.exe</c> path for context menu registration.</param>
    /// <param name="isProcessElevated">Optional elevation probe override for testing.</param>
    /// <param name="supportBundleExporter">Optional read-only diagnostic support bundle exporter.</param>
    /// <param name="filePickerService">Optional save-file picker service for support bundle exports.</param>
    /// <param name="timeProvider">Optional clock used to timestamp support bundle filenames.</param>
    /// <param name="unifiedProxyService">Optional unified Scoop + <c>vfox</c> network proxy orchestrator.</param>
    /// <param name="selfUpdateLauncher">Optional GUI-only P2 detached Scoop self-update launcher.</param>
    /// <param name="appLifetimeService">Optional host lifetime bridge for graceful exit after detached self-update launch.</param>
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
        TaskDrawerViewModel? taskDrawer = null,
        IContextMenuRegistrar? contextMenuRegistrar = null,
        IUserPathRegistrar? userPathRegistrar = null,
        string? appExecutablePath = null,
        Func<bool>? isProcessElevated = null,
        ISupportBundleExporter? supportBundleExporter = null,
        IFilePickerService? filePickerService = null,
        TimeProvider? timeProvider = null,
        IUnifiedProxyService? unifiedProxyService = null,
        IDetachedSelfUpdateLauncher? selfUpdateLauncher = null,
        IAppLifetimeService? appLifetimeService = null)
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
        _contextMenuRegistrar = contextMenuRegistrar;
        _userPathRegistrar = userPathRegistrar;
        _supportBundleExporter = supportBundleExporter;
        _filePickerService = filePickerService;
        _unifiedProxyService = unifiedProxyService;
        _selfUpdateLauncher = selfUpdateLauncher;
        _appLifetimeService = appLifetimeService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _appExecutablePath = string.IsNullOrWhiteSpace(appExecutablePath) ? Environment.ProcessPath : appExecutablePath;
        _isProcessElevated = isProcessElevated ?? (static () => Environment.IsPrivilegedProcess);

        DataRoot = pathProvider.DataRoot;
        LogsDirectory = pathProvider.LogsDirectory;
        CurrentVersion = appVersion;

        var notConfigured = _errorCodeLocalizer.Localization.GetStringOrFallback("Settings_Proxy_OffBadge", "Off");
        _isInitializing = true;
        SelectedTheme = WinRackTheme.System;
        SelectedLanguage = WinRackLanguage.System;
        CustomScoopRoot = null;
        ResolvedScoopRoot = null;
        ResolvedScoopRootSource = ScoopRootSource.None;
        EnableClassicContextMenu = false;
        IsContextMenuRegistered = false;
        IsRunDirectoryOnPath = false;
        LanguageRestartNoticeVisible = false;
        LatestUpdate = null;
        UpdateStatusMessage = null;
        IsDetachedSelfUpdateEligible = false;
        StatusMessage = null;
        ErrorBanner = null;
        LastExportedBundlePath = null;
        HasLoaded = false;
        IsBusy = false;
        SelectedProxyMode = WinRackProxyMode.System;
        IsUnifiedProxyEnabled = false;
        UnifiedProxyUrlInput = string.Empty;
        ApplyProxyToScoop = true;
        ApplyProxyToVfox = true;
        IsUnifiedProxyAligned = true;
        ScoopProxySyncedWithWinRack = true;
        VfoxProxySyncedWithWinRack = true;
        HasScoopSocksWarning = false;
        ScoopProxyDetected = false;
        ScoopProxyEnabled = false;
        ScoopProxyDisplay = notConfigured;
        VfoxProxyDetected = false;
        VfoxProxyEnabled = false;
        VfoxProxyDisplay = notConfigured;
        WinRackSavedProxyDisplay = notConfigured;
        ScoopProxyPreviewDisplay = "default";
        VfoxProxyPreviewDisplay = "enable: false";
        UnifiedProxyAlignmentSummary = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Overview_Proxy_Disabled",
            "Direct connection (proxy off)");
        _isInitializing = false;
        RefreshProxyPreviews();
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
    /// Gets the supported unified network proxy modes for UI bindings.
    /// </summary>
    public IReadOnlyList<WinRackProxyMode> AvailableProxyModes { get; } =
        [WinRackProxyMode.System, WinRackProxyMode.None, WinRackProxyMode.Custom];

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
    /// Gets a value indicating whether the running WinRack instance is Scoop-managed and eligible for P2 detached self-update.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDetachedSelfUpdateEligible { get; set; }

    /// <summary>
    /// Gets a value indicating whether the P2 detached Scoop self-update action button should be visible.
    /// </summary>
    public bool ShowDetachedSelfUpdateButton => IsDetachedSelfUpdateEligible && LatestUpdate?.IsUpdateAvailable == true;

    /// <summary>
    /// Gets a value indicating whether the P2 detached Scoop self-update command can execute right now.
    /// </summary>
    public bool CanLaunchDetachedSelfUpdate => !IsBusy && IsDetachedSelfUpdateEligible && _selfUpdateLauncher is not null;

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
    /// Gets or sets whether the Explorer classic context menu verb is enabled in settings.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableClassicContextMenu { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack's Explorer classic context menu verb is currently registered in HKCU.
    /// </summary>
    [ObservableProperty]
    public partial bool IsContextMenuRegistered { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack's <c>run/</c> directory is registered on User <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunDirectoryOnPath { get; set; }

    /// <summary>
    /// Gets the normalized local path of the most recently exported support bundle archive, if any.
    /// </summary>
    [ObservableProperty]
    public partial string? LastExportedBundlePath { get; set; }

    /// <summary>
    /// Gets or sets the selected WinRack unified proxy mode (<see cref="WinRackProxyMode.System"/>,
    /// <see cref="WinRackProxyMode.None"/>, or <see cref="WinRackProxyMode.Custom"/>).
    /// </summary>
    [ObservableProperty]
    public partial WinRackProxyMode SelectedProxyMode { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedProxyMode"/> is <see cref="WinRackProxyMode.Custom"/>.
    /// </summary>
    public bool IsCustomProxyMode => SelectedProxyMode == WinRackProxyMode.Custom;

    /// <summary>
    /// Gets or sets whether the unified Scoop + <c>vfox</c> proxy toggle is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnifiedProxyEnabled { get; set; }

    /// <summary>
    /// Gets or sets the transient proxy endpoint URL typed by the user (never pre-populated with stored secrets).
    /// </summary>
    [ObservableProperty]
    public partial string UnifiedProxyUrlInput { get; set; }

    /// <summary>
    /// Gets or sets whether unified proxy updates apply to Scoop (<c>config.json</c>).
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyProxyToScoop { get; set; }

    /// <summary>
    /// Gets or sets whether unified proxy updates apply to <c>vfox</c> (<c>config.yaml</c>).
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyProxyToVfox { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop and <c>vfox</c> currently agree on proxy state and endpoint.
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnifiedProxyAligned { get; set; }

    /// <summary>
    /// Gets a value indicating whether a local Scoop installation or config was detected.
    /// </summary>
    [ObservableProperty]
    public partial bool ScoopProxyDetected { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop currently has an active proxy configured.
    /// </summary>
    [ObservableProperty]
    public partial bool ScoopProxyEnabled { get; set; }

    /// <summary>
    /// Gets the secret-redacted Scoop proxy status summary shown on the Settings proxy card.
    /// </summary>
    [ObservableProperty]
    public partial string ScoopProxyDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether a local <c>vfox</c> home or config was detected.
    /// </summary>
    [ObservableProperty]
    public partial bool VfoxProxyDetected { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> currently has <c>proxy.enable</c> turned on.
    /// </summary>
    [ObservableProperty]
    public partial bool VfoxProxyEnabled { get; set; }

    /// <summary>
    /// Gets the secret-redacted <c>vfox</c> proxy status summary shown on the Settings proxy card.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxProxyDisplay { get; set; }

    /// <summary>
    /// Gets the localized alignment summary badge text for Scoop and <c>vfox</c> proxy configuration.
    /// </summary>
    [ObservableProperty]
    public partial string UnifiedProxyAlignmentSummary { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop currently matches WinRack's unified proxy preference.
    /// </summary>
    [ObservableProperty]
    public partial bool ScoopProxySyncedWithWinRack { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> currently matches WinRack's unified proxy preference.
    /// </summary>
    [ObservableProperty]
    public partial bool VfoxProxySyncedWithWinRack { get; set; }

    /// <summary>
    /// Gets a value indicating whether the active or drafted custom proxy uses a SOCKS scheme with limited Scoop compatibility.
    /// </summary>
    [ObservableProperty]
    public partial bool HasScoopSocksWarning { get; set; }

    /// <summary>
    /// Gets the secret-redacted proxy URL stored in WinRack <c>settings.json</c>.
    /// </summary>
    [ObservableProperty]
    public partial string WinRackSavedProxyDisplay { get; set; }

    /// <summary>
    /// Gets the live preview of the formatted <c>proxy</c> value that will be written to Scoop <c>config.json</c>.
    /// </summary>
    [ObservableProperty]
    public partial string ScoopProxyPreviewDisplay { get; set; }

    /// <summary>
    /// Gets the live preview of the formatted proxy configuration that will be written to <c>vfox</c> <c>config.yaml</c>.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxProxyPreviewDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether unified proxy management commands can currently run.
    /// </summary>
    public bool CanManageUnifiedProxy => !IsBusy && _unifiedProxyService is not null;

    /// <summary>
    /// Gets a value indicating whether host integration registrars are wired in DI.
    /// </summary>
    public bool CanManageHostIntegration => _contextMenuRegistrar is not null && _userPathRegistrar is not null;

    /// <summary>
    /// Gets a value indicating whether the current session is elevated.
    /// </summary>
    public bool IsRunningElevated => _isProcessElevated();

    /// <summary>
    /// Gets a value indicating whether settings controls may edit and save preferences.
    /// </summary>
    public bool CanEditSettings => HasLoaded && !IsBusy;

    /// <summary>
    /// Gets a value indicating whether sanitized diagnostic support bundle export is ready to run.
    /// </summary>
    public bool CanExportSupportBundle => !IsBusy && _supportBundleExporter is not null && _filePickerService is not null;

    /// <summary>
    /// Gets a value indicating whether the classic Explorer context menu verb can be toggled right now.
    /// </summary>
    public bool CanToggleClassicContextMenu => CanEditSettings && _contextMenuRegistrar is not null;

    /// <summary>
    /// Gets a value indicating whether host PATH/context menu cleanup can execute right now.
    /// </summary>
    public bool CanCleanupHostEnvironment => CanEditSettings && _userPathRegistrar is not null;

    /// <summary>
    /// Gets localized live registration state text for Explorer classic context menu integration.
    /// </summary>
    public string ClassicContextMenuStatusText => IsContextMenuRegistered
        ? _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Settings_HostIntegration_ContextMenuRegistered",
            "Registered in HKCU for files, folders, and directory backgrounds.")
        : _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Settings_HostIntegration_ContextMenuNotRegistered",
            "Not registered in HKCU Explorer context menus.");

    /// <summary>
    /// Gets localized live registration state text for User <c>PATH</c> integration.
    /// </summary>
    public string RunPathStatusText => IsRunDirectoryOnPath
        ? _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Settings_HostIntegration_RunPathRegistered",
            "WinRack run/ directory is active on User PATH.")
        : _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Settings_HostIntegration_RunPathNotRegistered",
            "WinRack run/ directory is not currently on User PATH.");

    partial void OnIsContextMenuRegisteredChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(ClassicContextMenuStatusText));
    }

    partial void OnIsRunDirectoryOnPathChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(RunPathStatusText));
    }

    partial void OnIsBusyChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            NotifyEditableCommandStates();
        }
    }

    partial void OnHasLoadedChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(CanEditSettings));
            OnPropertyChanged(nameof(CanToggleClassicContextMenu));
            OnPropertyChanged(nameof(CanCleanupHostEnvironment));
            SaveSettingsCommand.NotifyCanExecuteChanged();
            BrowseCustomScoopRootCommand.NotifyCanExecuteChanged();
            ClearCustomScoopRootCommand.NotifyCanExecuteChanged();
            SetClassicContextMenuCommand.NotifyCanExecuteChanged();
            CleanupHostEnvironmentCommand.NotifyCanExecuteChanged();
        }
    }

    private void NotifyEditableCommandStates()
    {
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanExportSupportBundle));
        OnPropertyChanged(nameof(CanToggleClassicContextMenu));
        OnPropertyChanged(nameof(CanCleanupHostEnvironment));
        OnPropertyChanged(nameof(CanManageUnifiedProxy));
        OnPropertyChanged(nameof(CanLaunchDetachedSelfUpdate));
        SaveSettingsCommand.NotifyCanExecuteChanged();
        BrowseCustomScoopRootCommand.NotifyCanExecuteChanged();
        ClearCustomScoopRootCommand.NotifyCanExecuteChanged();
        ExportSupportBundleCommand.NotifyCanExecuteChanged();
        RollbackSnapshotCommand.NotifyCanExecuteChanged();
        SetClassicContextMenuCommand.NotifyCanExecuteChanged();
        CleanupHostEnvironmentCommand.NotifyCanExecuteChanged();
        ApplyUnifiedProxyCommand.NotifyCanExecuteChanged();
        ClearUnifiedProxyCommand.NotifyCanExecuteChanged();
        SaveAndSyncUnifiedProxyCommand.NotifyCanExecuteChanged();
        SyncAllProxyFromWinRackCommand.NotifyCanExecuteChanged();
        LaunchDetachedSelfUpdateCommand.NotifyCanExecuteChanged();
    }

    partial void OnLatestUpdateChanged(UpdateCheckResult? value)
    {
        _ = value;
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(ShowDetachedSelfUpdateButton));
        }
    }

    partial void OnIsDetachedSelfUpdateEligibleChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(ShowDetachedSelfUpdateButton));
            OnPropertyChanged(nameof(CanLaunchDetachedSelfUpdate));
            LaunchDetachedSelfUpdateCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnSelectedProxyModeChanged(WinRackProxyMode value)
    {
        _ = value;
        if (_isInitializing)
        {
            return;
        }

        OnPropertyChanged(nameof(IsCustomProxyMode));
        IsUnifiedProxyEnabled = SelectedProxyMode == WinRackProxyMode.Custom;
        RefreshProxyPreviews();
    }

    partial void OnUnifiedProxyUrlInputChanged(string value)
    {
        _ = value;
        if (!_isInitializing)
        {
            RefreshProxyPreviews();
        }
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
            var (settingsResult, snapshotsResult, contextMenuResult, runPathResult, proxyResult, selfUpdateEligResult) = await Task.Run(
                async () =>
                {
                    var loadedSettings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
                    var loadedSnapshots = await _changeJournal.ListSnapshotsAsync(cancellationToken).ConfigureAwait(false);
                    var ctxResult = _contextMenuRegistrar is not null
                        ? await _contextMenuRegistrar.IsRegisteredAsync(cancellationToken).ConfigureAwait(false)
                        : WinRackResult.Ok(false);
                    var pathResult = _userPathRegistrar is not null
                        ? await _userPathRegistrar.IsRunDirectoryRegisteredAsync(cancellationToken).ConfigureAwait(false)
                        : WinRackResult.Ok(false);
                    var unifiedProxy = _unifiedProxyService is not null
                        ? await _unifiedProxyService.ReadStateAsync(cancellationToken).ConfigureAwait(false)
                        : (WinRackResult<UnifiedProxySnapshot>?)null;
                    var selfUpdateElig = _selfUpdateLauncher is not null
                        ? await _selfUpdateLauncher.CheckEligibilityAsync(_appExecutablePath, cancellationToken).ConfigureAwait(false)
                        : (WinRackResult<DetachedSelfUpdateEligibility>?)null;
                    return (loadedSettings, loadedSnapshots, ctxResult, pathResult, unifiedProxy, selfUpdateElig);
                },
                cancellationToken).ConfigureAwait(false);

            var contextMenuRegistered = contextMenuResult.TryGetSuccess(out var ctxReg) && ctxReg;
            var runPathRegistered = runPathResult.TryGetSuccess(out var pathReg) && pathReg;
            var resolvedSelfUpdateElig = selfUpdateEligResult is { } eligOutcome && eligOutcome.TryGetSuccess(out var elig)
                ? elig
                : null;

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

                IsContextMenuRegistered = contextMenuRegistered;
                IsRunDirectoryOnPath = runPathRegistered;
                _selfUpdateEligibility = resolvedSelfUpdateElig;
                IsDetachedSelfUpdateEligible = resolvedSelfUpdateElig?.IsEligible == true;
                ApplySnapshotsResult(snapshotsResult);
                if (proxyResult is { } prxOutcome && prxOutcome.TryGetSuccess(out var proxySnapshot))
                {
                    ApplyUnifiedProxySnapshot(proxySnapshot);
                }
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

    [RelayCommand(CanExecute = nameof(CanExportSupportBundle))]
    private async Task ExportSupportBundleAsync(CancellationToken cancellationToken = default)
    {
        if (_supportBundleExporter is null || _filePickerService is null)
        {
            return;
        }

        var markedBusy = false;
        try
        {
            var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_SupportBundle_Title",
                "Export sanitized diagnostic support bundle");
            var confirmMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_SupportBundle_Message",
                "WinRack redacts known credentials and user-profile paths, excludes full environment variables, launcher targets, and raw audit rows, and reads files without acquiring write locks. Review the generated ZIP before sharing it publicly.");
            var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_SupportBundle_PrimaryAction",
                "Choose save location");

            var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }

            var zipLabel = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Settings_SupportBundle_SaveFilterLabel",
                "ZIP Archive");
            var suggestedFileName = string.Format(
                CultureInfo.InvariantCulture,
                "winrack-support-{0:yyyyMMdd-HHmmss}.zip",
                _timeProvider.GetUtcNow());

            var selectedPath = await _filePickerService.PickSaveFileAsync(
                suggestedFileName,
                zipLabel,
                ".zip",
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return;
            }

            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsBusy = true;
                markedBusy = true;
                ErrorBanner = null;
                StatusMessage = null;
            }).ConfigureAwait(false);

            var exportResult = await Task.Run(
                () => _supportBundleExporter.ExportAsync(selectedPath, options: null, cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!exportResult.TryGetSuccess(out var exported))
                {
                    exportResult.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                LastExportedBundlePath = exported.OutputZipPath;
                StatusMessage = exported.LogsTruncated
                    ? _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Settings_SupportBundle_ExportedTruncated",
                        string.Format(
                            CultureInfo.CurrentCulture,
                            "Exported sanitized support bundle to {0} (some older log lines were omitted to respect the 10 MB limit).",
                            exported.OutputZipPath),
                        exported.OutputZipPath)
                    : _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Settings_SupportBundle_Exported",
                        string.Format(
                            CultureInfo.CurrentCulture,
                            "Exported sanitized support bundle to {0}.",
                            exported.OutputZipPath),
                        exported.OutputZipPath);
                _shellLauncher.RevealInExplorer(exported.OutputZipPath);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly across dialog, picker, or bundle generation.
        }
        finally
        {
            if (markedBusy)
            {
                await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
            }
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

    [RelayCommand(CanExecute = nameof(CanLaunchDetachedSelfUpdate))]
    private async Task LaunchDetachedSelfUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (_selfUpdateLauncher is null)
        {
            return;
        }

        _ = await SelfUpdateDialogRunner.TryPromptAndLaunchAsync(
            _selfUpdateLauncher,
            _dialogService,
            _taskDrawer,
            _appLifetimeService,
            _errorCodeLocalizer,
            _uiDispatcher,
            error => ErrorBanner = error,
            currentVersion: CurrentVersion,
            latestVersion: LatestUpdate?.LatestVersion,
            cachedEligibility: _selfUpdateEligibility,
            currentExecutablePath: _appExecutablePath,
            cancellationToken).ConfigureAwait(false);
    }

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
            var confirmAction = hasConflicts
                ? _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RollbackConflict_PrimaryAction", "Overwrite & restore")
                : _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RollbackConfirm_PrimaryAction", "Restore snapshot");

            var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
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
            var proxyRefresh = _unifiedProxyService is not null
                ? await _unifiedProxyService.ReadStateAsync(writeCts.Token).ConfigureAwait(false)
                : (WinRackResult<UnifiedProxySnapshot>?)null;

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ApplySnapshotsResult(snapshotsResult);
                if (proxyRefresh is { } prxOutcome && prxOutcome.TryGetSuccess(out var refreshedProxy))
                {
                    ApplyUnifiedProxySnapshot(refreshedProxy);
                }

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
        EnableClassicContextMenu = settings.EnableClassicContextMenu;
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

    [RelayCommand(CanExecute = nameof(CanManageUnifiedProxy))]
    private async Task SaveAndSyncUnifiedProxyAsync(CancellationToken cancellationToken = default)
    {
        if (_unifiedProxyService is null)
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
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var customUrl = SelectedProxyMode == WinRackProxyMode.Custom && !string.IsNullOrWhiteSpace(UnifiedProxyUrlInput)
                ? UnifiedProxyUrlInput.Trim()
                : null;
            var request = new UnifiedProxySaveRequest(
                Mode: SelectedProxyMode,
                CustomProxyUrl: customUrl,
                SyncToScoop: ApplyProxyToScoop,
                SyncToVfox: ApplyProxyToVfox,
                ClearSavedUrlWhenDisabled: false);

            var saveResult = await _unifiedProxyService.SaveAndSyncAsync(request, writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ApplySnapshotsResult(snapshotsResult);
                ApplyUnifiedProxyOutcome(
                    saveResult,
                    "Settings_Proxy_SavedAndSynced",
                    "Saved WinRack unified proxy settings and synchronized selected engines.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window shutdown.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageUnifiedProxy))]
    private async Task SyncAllProxyFromWinRackAsync(CancellationToken cancellationToken = default)
    {
        if (_unifiedProxyService is null)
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
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var syncResult = await _unifiedProxyService.SyncAllFromWinRackAsync(writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ApplySnapshotsResult(snapshotsResult);
                ApplyUnifiedProxyOutcome(
                    syncResult,
                    "Settings_Proxy_SyncedAll",
                    "Synchronized Scoop and vfox proxy configurations from WinRack.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window shutdown.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageUnifiedProxy))]
    private Task ApplyUnifiedProxyAsync(CancellationToken cancellationToken = default)
        => ExecuteUnifiedProxyUpdateAsync(
            enable: IsUnifiedProxyEnabled,
            proxyUrl: string.IsNullOrWhiteSpace(UnifiedProxyUrlInput) ? null : UnifiedProxyUrlInput.Trim(),
            clearSavedUrl: false,
            successKey: "Settings_Proxy_Applied",
            successFallback: "Applied unified network proxy settings cleanly without CLI credential exposure.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanManageUnifiedProxy))]
    private Task ClearUnifiedProxyAsync(CancellationToken cancellationToken = default)
        => ExecuteUnifiedProxyUpdateAsync(
            enable: false,
            proxyUrl: null,
            clearSavedUrl: true,
            successKey: "Settings_Proxy_Cleared",
            successFallback: "Disabled proxy and cleared saved proxy endpoint.",
            cancellationToken);

    private async Task ExecuteUnifiedProxyUpdateAsync(
        bool enable,
        string? proxyUrl,
        bool clearSavedUrl,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
    {
        if (_unifiedProxyService is null)
        {
            return;
        }

        if (!ApplyProxyToScoop && !ApplyProxyToVfox)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Settings_Proxy_SelectTargetError",
                    "Select at least one target engine (Scoop or vfox).");
            }).ConfigureAwait(false);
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

            var request = new UnifiedProxyApplyRequest(
                Enable: enable,
                ProxyUrl: proxyUrl,
                ApplyToScoop: ApplyProxyToScoop,
                ApplyToVfox: ApplyProxyToVfox,
                ClearSavedUrl: clearSavedUrl);

            var applyResult = await _unifiedProxyService.ApplyAsync(request, writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ApplySnapshotsResult(snapshotsResult);
                if (!applyResult.TryGetSuccess(out var outcome))
                {
                    applyResult.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                ApplyUnifiedProxySnapshot(outcome.Snapshot);
                if (outcome.IsFullySucceeded)
                {
                    UnifiedProxyUrlInput = string.Empty;
                    StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(successKey, successFallback);
                    return;
                }

                List<string> errors = [];
                if (outcome.ScoopFailure is { } scoopFail)
                {
                    errors.Add($"Scoop: {_errorCodeLocalizer.FormatFailure(scoopFail)}");
                }

                if (outcome.VfoxFailure is { } vfoxFail)
                {
                    errors.Add($"vfox: {_errorCodeLocalizer.FormatFailure(vfoxFail)}");
                }

                ErrorBanner = string.Join(" | ", errors);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window shutdown.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    private void ApplyUnifiedProxyOutcome(
        WinRackResult<UnifiedProxyApplyResult> result,
        string successKey,
        string successFallback)
    {
        if (!result.TryGetSuccess(out var outcome))
        {
            result.TryGetFailure(out var failure);
            ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
            return;
        }

        ApplyUnifiedProxySnapshot(outcome.Snapshot);
        if (outcome.IsFullySucceeded)
        {
            UnifiedProxyUrlInput = string.Empty;
            StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(successKey, successFallback);
            return;
        }

        List<string> errors = [];
        if (outcome.SettingsFailure is { } settingsFail)
        {
            errors.Add($"WinRack: {_errorCodeLocalizer.FormatFailure(settingsFail)}");
        }

        if (outcome.ScoopFailure is { } scoopFail)
        {
            errors.Add($"Scoop: {_errorCodeLocalizer.FormatFailure(scoopFail)}");
        }

        if (outcome.VfoxFailure is { } vfoxFail)
        {
            errors.Add($"vfox: {_errorCodeLocalizer.FormatFailure(vfoxFail)}");
        }

        ErrorBanner = string.Join(" | ", errors);
    }

    private void ApplyUnifiedProxySnapshot(UnifiedProxySnapshot snapshot)
    {
        var loc = _errorCodeLocalizer.Localization;
        var offLabel = loc.GetStringOrFallback("Settings_Proxy_OffBadge", "Off");
        var notDetectedLabel = loc.GetStringOrFallback("Settings_Proxy_NotDetected", "Not detected");

        ScoopProxyDetected = snapshot.ScoopDetected;
        ScoopProxyEnabled = snapshot.ScoopProxyEnabled;
        ScoopProxyDisplay = ResolveEngineProxyDisplay(
            snapshot.ScoopDetected,
            snapshot.ScoopProxyEnabled,
            snapshot.ScoopProxyDisplay,
            offLabel,
            notDetectedLabel);

        VfoxProxyDetected = snapshot.VfoxDetected;
        VfoxProxyEnabled = snapshot.VfoxProxyEnabled;
        VfoxProxyDisplay = ResolveEngineProxyDisplay(
            snapshot.VfoxDetected,
            snapshot.VfoxProxyEnabled,
            snapshot.VfoxProxyDisplay,
            offLabel,
            notDetectedLabel);

        SelectedProxyMode = snapshot.WinRackMode;
        ScoopProxySyncedWithWinRack = snapshot.ScoopSyncedWithWinRack;
        VfoxProxySyncedWithWinRack = snapshot.VfoxSyncedWithWinRack;
        _persistedWinRackProxyDisplay = string.IsNullOrWhiteSpace(snapshot.WinRackProxyDisplay)
            ? null
            : snapshot.WinRackProxyDisplay;
        WinRackSavedProxyDisplay = _persistedWinRackProxyDisplay ?? offLabel;

        var anyEnabled = snapshot.ScoopProxyEnabled || snapshot.VfoxProxyEnabled;
        IsUnifiedProxyEnabled = anyEnabled;
        IsUnifiedProxyAligned = snapshot.IsAligned;

        if (!anyEnabled && snapshot.WinRackMode == WinRackProxyMode.None)
        {
            UnifiedProxyAlignmentSummary = loc.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        }
        else if (!snapshot.IsAligned || !snapshot.ScoopSyncedWithWinRack || !snapshot.VfoxSyncedWithWinRack)
        {
            UnifiedProxyAlignmentSummary = loc.GetStringOrFallback("Overview_Proxy_OutOfSync", "Scoop & vfox proxy out of sync");
        }
        else if (snapshot.WinRackMode == WinRackProxyMode.System)
        {
            UnifiedProxyAlignmentSummary = loc.GetStringOrFallback("Settings_Proxy_ModeSystemSummary", "Follow system proxy (synced)");
        }
        else
        {
            UnifiedProxyAlignmentSummary = loc.GetStringOrFallback("Overview_Proxy_Aligned", "Unified proxy active & aligned");
        }

        RefreshProxyPreviews(snapshot.WinRackProxyDisplay, snapshot.HasScoopSocksCompatibilityWarning);
    }

    private void RefreshProxyPreviews(string? persistedCustomDisplay = null, bool snapshotHasSocksWarning = false)
    {
        if (SelectedProxyMode == WinRackProxyMode.System)
        {
            ScoopProxyPreviewDisplay = "default";
            VfoxProxyPreviewDisplay = "enable: false (system env)";
            HasScoopSocksWarning = false;
            return;
        }

        if (SelectedProxyMode == WinRackProxyMode.None)
        {
            ScoopProxyPreviewDisplay = "none";
            VfoxProxyPreviewDisplay = "enable: false";
            HasScoopSocksWarning = false;
            return;
        }

        var draft = UnifiedProxyUrlInput?.Trim();
        var effectivePreview = !string.IsNullOrWhiteSpace(draft)
            ? draft
            : persistedCustomDisplay ?? _persistedWinRackProxyDisplay;

        if (string.IsNullOrWhiteSpace(effectivePreview))
        {
            ScoopProxyPreviewDisplay = "(enter proxy URL)";
            VfoxProxyPreviewDisplay = "(enter proxy URL)";
            HasScoopSocksWarning = snapshotHasSocksWarning;
            return;
        }

        var candidate = effectivePreview.Contains("://", StringComparison.Ordinal)
            ? effectivePreview
            : $"{Uri.UriSchemeHttp}://{effectivePreview}";
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
            var auth = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "***@";
            var port = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : string.Empty;
            var isSocks = uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase);

            HasScoopSocksWarning = isSocks;
            ScoopProxyPreviewDisplay = isSocks
                ? $"{uri.Scheme}://{auth}{host}{port}"
                : $"{auth}{host}{port}";
            VfoxProxyPreviewDisplay = $"enable: true · {uri.Scheme}://{auth}{host}{port}";
            return;
        }

        HasScoopSocksWarning = snapshotHasSocksWarning ||
                               effectivePreview.StartsWith("socks", StringComparison.OrdinalIgnoreCase);
        ScoopProxyPreviewDisplay = effectivePreview;
        VfoxProxyPreviewDisplay = $"enable: true · {effectivePreview}";
    }

    private static string ResolveEngineProxyDisplay(
        bool detected,
        bool enabled,
        string? redactedDisplay,
        string offLabel,
        string notDetectedLabel)
    {
        if (!detected)
        {
            return notDetectedLabel;
        }

        if (enabled)
        {
            return string.IsNullOrWhiteSpace(redactedDisplay) ? "On" : redactedDisplay;
        }

        return string.IsNullOrWhiteSpace(redactedDisplay) ? offLabel : $"{offLabel} ({redactedDisplay})";
    }

    [RelayCommand(CanExecute = nameof(CanToggleClassicContextMenu))]
    private async Task SetClassicContextMenuAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (_contextMenuRegistrar is null)
        {
            return;
        }

        var previousPreference = EnableClassicContextMenu;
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

            WinRackResult<ContextMenuMutationResult> registryResult;
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(_appExecutablePath))
                {
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        EnableClassicContextMenu = previousPreference;
                        ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Settings_HostIntegration_MissingAppPath",
                            "Could not determine WinRack.App.exe path for Explorer context menu registration.");
                    }).ConfigureAwait(false);
                    return;
                }

                var verbLabel = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Settings_ClassicContextMenu_VerbLabel",
                    "Add to WinRack");
                registryResult = await _contextMenuRegistrar.RegisterAsync(
                    _appExecutablePath,
                    verbLabel,
                    writeCts.Token).ConfigureAwait(false);
            }
            else
            {
                registryResult = await _contextMenuRegistrar.UnregisterAsync(writeCts.Token).ConfigureAwait(false);
            }

            if (registryResult.TryGetFailure(out var regFailure))
            {
                var actualRegisteredResult = await _contextMenuRegistrar.IsRegisteredAsync(writeCts.Token).ConfigureAwait(false);
                var actualRegistered = actualRegisteredResult.TryGetSuccess(out var isReg) && isReg;
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    EnableClassicContextMenu = previousPreference;
                    IsContextMenuRegistered = actualRegistered;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(regFailure);
                }).ConfigureAwait(false);
                return;
            }

            var saveResult = await _settingsStore.SetClassicContextMenuEnabledAsync(enabled, writeCts.Token)
                .ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);
            var registeredNowResult = await _contextMenuRegistrar.IsRegisteredAsync(writeCts.Token).ConfigureAwait(false);
            var registeredNow = registeredNowResult.TryGetSuccess(out var regFlag) && regFlag;

            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsContextMenuRegistered = registeredNow;
                if (saveResult.TryGetSuccess(out var saved))
                {
                    EnableClassicContextMenu = saved.EnableClassicContextMenu;
                    StatusMessage = enabled
                        ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Settings_HostIntegration_ContextMenuEnabled",
                            "Classic Explorer context menu verb registered.")
                        : _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Settings_HostIntegration_ContextMenuDisabled",
                            "Classic Explorer context menu verb removed.");
                }
                else if (saveResult.TryGetFailure(out var saveFailure))
                {
                    EnableClassicContextMenu = previousPreference;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(saveFailure);
                }

                ApplySnapshotsResult(snapshotsResult);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by shutdown confirmation while applying registry integration.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCleanupHostEnvironment))]
    private async Task CleanupHostEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        if (_userPathRegistrar is null)
        {
            return;
        }

        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_CleanupHost_Title",
            "Clean up Windows host registration");
        var confirmMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_CleanupHost_Message",
            "Remove WinRack's run/ directory from User PATH and unregister the classic Explorer context menu? Your WinRack settings, shortcuts, and Scoop apps remain intact on disk.");
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_CleanupHost_PrimaryAction",
            "Clean up registration");

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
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
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            string? failureMessage = null;

            var pathResult = await _userPathRegistrar.RemoveRunDirectoryAsync(writeCts.Token).ConfigureAwait(false);
            if (pathResult.TryGetFailure(out var pathFailure))
            {
                failureMessage = _errorCodeLocalizer.FormatFailure(pathFailure);
            }

            if (_contextMenuRegistrar is not null)
            {
                var ctxResult = await _contextMenuRegistrar.UnregisterAsync(writeCts.Token).ConfigureAwait(false);
                if (ctxResult.TryGetFailure(out var ctxFailure))
                {
                    failureMessage ??= _errorCodeLocalizer.FormatFailure(ctxFailure);
                }
                else
                {
                    var saveResult = await _settingsStore.SetClassicContextMenuEnabledAsync(false, writeCts.Token)
                        .ConfigureAwait(false);
                    if (saveResult.TryGetFailure(out var saveFailure))
                    {
                        failureMessage ??= _errorCodeLocalizer.FormatFailure(saveFailure);
                    }
                }
            }

            var pathRegisteredResult = await _userPathRegistrar.IsRunDirectoryRegisteredAsync(writeCts.Token)
                .ConfigureAwait(false);
            var pathRegisteredNow = pathRegisteredResult.TryGetSuccess(out var pathFlag) && pathFlag;
            var ctxRegisteredResult = _contextMenuRegistrar is not null
                ? await _contextMenuRegistrar.IsRegisteredAsync(writeCts.Token).ConfigureAwait(false)
                : WinRackResult.Ok(false);
            var ctxRegisteredNow = ctxRegisteredResult.TryGetSuccess(out var ctxFlag) && ctxFlag;
            var loadedSettings = await _settingsStore.LoadAsync(writeCts.Token).ConfigureAwait(false);
            var snapshotsResult = await _changeJournal.ListSnapshotsAsync(writeCts.Token).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsRunDirectoryOnPath = pathRegisteredNow;
                IsContextMenuRegistered = ctxRegisteredNow;
                if (loadedSettings.TryGetSuccess(out var loaded))
                {
                    EnableClassicContextMenu = loaded.Settings.EnableClassicContextMenu;
                }

                if (failureMessage is not null)
                {
                    ErrorBanner = failureMessage;
                }
                else
                {
                    StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Settings_HostIntegration_CleanedUp",
                        "Removed WinRack User PATH and Explorer context menu registrations.");
                }

                ApplySnapshotsResult(snapshotsResult);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by shutdown confirmation while cleaning host registration.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }
}
