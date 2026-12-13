using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

/// <summary>
/// ViewModel driving the SDKs Overview panel: <c>vfox</c> runtime probe, installed global SDK matrix,
/// <c>WM_SETTINGCHANGE</c> global switching, read-only <c>vfox doctor --json</c> diagnostics, and <c>.vfox.toml</c> export entry.
/// </summary>
public sealed partial class SdksOverviewViewModel : ObservableObject, IDisposable
{
    private readonly IVfoxService _vfoxService;
    private readonly IVfoxTomlGenerator _tomlGenerator;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerService _filePickerService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IPathConflictAnalyzer? _pathConflictAnalyzer;
    private readonly INavigationService? _navigationService;
    private readonly Lock _syncLock = new();
    private readonly bool _isInitializing;

    private IReadOnlyList<VfoxInstalledSdk> _allSdks = [];
    private IReadOnlyList<VfoxAliasEntry> _allAliases = [];
    private readonly List<string> _sessionIgnoredDoctorFindings = [];
    private string? _pendingSdkSelection;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _doctorCts;
    private long _loadVersion;
    private long _doctorVersion;
    private bool _disposed;

    /// <summary>
    /// Occurs on the UI dispatcher after a global version switch, receipt adoption, or drift reinstall modifies SDK state.
    /// </summary>
    public event EventHandler? InventoryChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdksOverviewViewModel"/> class.
    /// </summary>
    /// <param name="vfoxService">Domain service for <c>vfox</c> CLI operations.</param>
    /// <param name="tomlGenerator">Project manifest generator for <c>.vfox.toml</c> exports.</param>
    /// <param name="taskDrawer">Shared bottom task output drawer.</param>
    /// <param name="dialogService">Modal confirmation dialog service.</param>
    /// <param name="filePickerService">Folder picker abstraction passed to export dialogs.</param>
    /// <param name="errorCodeLocalizer">Error and UI string localizer.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="pathConflictAnalyzer">Optional read-only <c>PATH</c> shadow conflict analyzer.</param>
    /// <param name="navigationService">Optional navigation service for conflict deep-link actions.</param>
    public SdksOverviewViewModel(
        IVfoxService vfoxService,
        IVfoxTomlGenerator tomlGenerator,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IFilePickerService filePickerService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        IPathConflictAnalyzer? pathConflictAnalyzer = null,
        INavigationService? navigationService = null)
    {
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(tomlGenerator);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _vfoxService = vfoxService;
        _tomlGenerator = tomlGenerator;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _filePickerService = filePickerService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _pathConflictAnalyzer = pathConflictAnalyzer;
        _navigationService = navigationService;

        _isInitializing = true;
        Environment = null;
        IsVfoxAvailable = false;
        IsVfoxMissing = false;
        IsVfoxVersionUnreadable = false;
        IsVfoxTooOld = false;
        IsScoopManaged = false;
        HasDualHomeNotice = false;
        EnvironmentSummaryText = string.Empty;
        EnvironmentVersionBadgeText = string.Empty;
        VfoxHomeDisplay = string.Empty;
        SearchQuery = string.Empty;
        SelectedSdk = null;
        IsLoading = false;
        IsDoctorRunning = false;
        HasDoctorReport = false;
        IsDoctorHealthy = true;
        HasAdoptableReceipts = false;
        DoctorIssueCount = 0;
        SessionIgnoredDoctorFindingCount = 0;
        PathConflictCount = 0;
        HasPathConflicts = false;
        EffectivePathEntryCount = 0;
        ErrorBanner = null;
        StatusMessage = null;
        HasInstalledSdks = false;
        IsEmptyInventory = true;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the latest probed <c>vfox</c> runtime environment state.
    /// </summary>
    [ObservableProperty]
    public partial VfoxEnvironmentInfo? Environment { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> is installed and satisfies the minimum semantic version (<c>1.1.0</c>).
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseGlobalVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(UnuseGlobalVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunDoctorCommand))]
    [NotifyCanExecuteChangedFor(nameof(AdoptReceiptsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReinstallDriftedSdkCommand))]
    [NotifyCanExecuteChangedFor(nameof(MuteDoctorFindingForRunCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearSessionIgnoredDoctorFindingsCommand))]
    public partial bool IsVfoxAvailable { get; set; }

    /// <summary>
    /// Gets a value indicating whether no <c>vfox.exe</c> executable was discovered.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSharedEnvironmentAlerts))]
    public partial bool IsVfoxMissing { get; set; }

    /// <summary>
    /// Gets a value indicating whether a detected <c>vfox.exe</c> executable failed to report a parseable version.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSharedEnvironmentAlerts))]
    public partial bool IsVfoxVersionUnreadable { get; set; }

    /// <summary>
    /// Gets a value indicating whether a detected <c>vfox.exe</c> is older than <c>1.1.0</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSharedEnvironmentAlerts))]
    public partial bool IsVfoxTooOld { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> is managed under Scoop.
    /// </summary>
    [ObservableProperty]
    public partial bool IsScoopManaged { get; set; }

    /// <summary>
    /// Gets a value indicating whether both <c>.vfox</c> and legacy <c>.version-fox</c> exist on disk.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSharedEnvironmentAlerts))]
    public partial bool HasDualHomeNotice { get; set; }

    /// <summary>
    /// Gets a value indicating whether any shared environment warning or notice banner is currently open.
    /// </summary>
    public bool HasSharedEnvironmentAlerts => IsVfoxMissing || IsVfoxVersionUnreadable || IsVfoxTooOld || HasDualHomeNotice;

    /// <summary>
    /// Gets a localized summary describing <c>vfox</c> path and version status.
    /// </summary>
    [ObservableProperty]
    public partial string EnvironmentSummaryText { get; set; }

    /// <summary>
    /// Gets a compact <c>vfox</c> version badge label (for example <c>vfox v1.1.1</c>) shown in the page header.
    /// </summary>
    [ObservableProperty]
    public partial string EnvironmentVersionBadgeText { get; set; }

    /// <summary>
    /// Gets the resolved <c>vfox</c> home directory path or localized fallback text.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxHomeDisplay { get; set; }

    /// <summary>
    /// Gets or sets the filter text matched against installed SDK names and versions.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the currently selected installed SDK in the master list.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnuseGlobalVersionCommand))]
    public partial VfoxInstalledSdk? SelectedSdk { get; set; }

    /// <summary>
    /// Gets a value indicating whether environment probing and inventory loading are in progress.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand))]
    [NotifyCanExecuteChangedFor(nameof(UseGlobalVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(UnuseGlobalVersionCommand))]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox doctor --json</c> is executing.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunDoctorCommand))]
    [NotifyCanExecuteChangedFor(nameof(AdoptReceiptsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReinstallDriftedSdkCommand))]
    [NotifyCanExecuteChangedFor(nameof(MuteDoctorFindingForRunCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearSessionIgnoredDoctorFindingsCommand))]
    public partial bool IsDoctorRunning { get; set; }

    /// <summary>
    /// Gets a value indicating whether a doctor diagnostic report has been loaded.
    /// </summary>
    [ObservableProperty]
    public partial bool HasDoctorReport { get; set; }

    /// <summary>
    /// Gets a value indicating whether the latest doctor report passed with zero warnings or errors.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDoctorHealthy { get; set; }

    /// <summary>
    /// Gets a value indicating whether the doctor report includes unignored receipt-adoption findings.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AdoptReceiptsCommand))]
    public partial bool HasAdoptableReceipts { get; set; }

    /// <summary>
    /// Gets the count of <c>vfox doctor</c> findings returned by the latest diagnostic scan.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalDiagnosticsCount))]
    [NotifyPropertyChangedFor(nameof(DiagnosticsTabLabel))]
    public partial int DoctorIssueCount { get; set; }

    /// <summary>
    /// Gets the number of diagnostic finding selectors muted for the current session via <c>vfox doctor --ignore</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSessionIgnoredDoctorFindings))]
    [NotifyCanExecuteChangedFor(nameof(ClearSessionIgnoredDoctorFindingsCommand))]
    public partial int SessionIgnoredDoctorFindingCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether any finding selectors are currently muted via <c>vfox doctor --ignore</c>.
    /// </summary>
    public bool HasSessionIgnoredDoctorFindings => SessionIgnoredDoctorFindingCount > 0;

    /// <summary>
    /// Gets the count of active (non-muted) <c>PATH</c> shadow conflicts detected across effective Windows <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalDiagnosticsCount))]
    [NotifyPropertyChangedFor(nameof(DiagnosticsTabLabel))]
    public partial int PathConflictCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether any <c>PATH</c> shadow conflicts were detected.
    /// </summary>
    [ObservableProperty]
    public partial bool HasPathConflicts { get; set; }

    /// <summary>
    /// Gets the total active diagnostics count across <c>vfox doctor</c> and <c>PATH</c> shadow conflicts.
    /// </summary>
    public int TotalDiagnosticsCount => DoctorIssueCount + PathConflictCount;

    /// <summary>
    /// Gets the localized Diagnostics tab label, appending the active issue count when non-zero.
    /// </summary>
    public string DiagnosticsTabLabel => TotalDiagnosticsCount > 0
        ? _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Tab_DiagnosticsWithCount",
            $"Diagnostics & PATH Conflicts ({TotalDiagnosticsCount})",
            TotalDiagnosticsCount)
        : _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Sdks_Tab_Diagnostics",
            "Diagnostics & PATH Conflicts");

    /// <summary>
    /// Gets the number of effective <c>PATH</c> directories captured by the latest diagnostic run.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEffectivePathEntries))]
    public partial int EffectivePathEntryCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether effective <c>PATH</c> directory entries are available for inspection.
    /// </summary>
    public bool HasEffectivePathEntries => EffectivePathEntryCount > 0;

    /// <summary>
    /// Gets the latest error banner message, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorBanner))]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets the latest completion/status message, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets a value indicating whether at least one installed SDK plugin exists.
    /// </summary>
    [ObservableProperty]
    public partial bool HasInstalledSdks { get; set; }

    /// <summary>
    /// Gets a value indicating whether the filtered inventory is empty.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEmptyInventory { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is non-empty.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is non-empty.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets the filtered collection of installed SDK groups.
    /// </summary>
    public ObservableCollection<VfoxInstalledSdk> FilteredSdks { get; } = [];

    /// <summary>
    /// Gets the installed versions of <see cref="SelectedSdk"/>.
    /// </summary>
    public ObservableCollection<VfoxSdkVersionInfo> SelectedSdkVersions { get; } = [];

    /// <summary>
    /// Gets the diagnostic findings returned by <c>vfox doctor --json</c>.
    /// </summary>
    public ObservableCollection<VfoxDoctorIssue> DoctorIssues { get; } = [];

    /// <summary>
    /// Gets the ordered effective Windows <c>PATH</c> directories inspected during diagnostics.
    /// </summary>
    public ObservableCollection<EffectivePathDirectory> EffectivePathEntries { get; } = [];

    /// <summary>
    /// Gets the detected <c>PATH</c> executable shadow conflicts ordered by command name.
    /// </summary>
    public ObservableCollection<PathShadowConflict> PathConflicts { get; } = [];

    /// <summary>
    /// Pre-selects an installed SDK by name immediately or once the next <see cref="LoadCommand"/> finishes.
    /// </summary>
    /// <param name="sdkName">Target SDK plugin identifier.</param>
    public void SelectSdkByName(string? sdkName)
    {
        if (string.IsNullOrWhiteSpace(sdkName))
        {
            return;
        }

        _pendingSdkSelection = sdkName.Trim();
        ApplyFilter();
    }

    /// <summary>
    /// Creates an initialized <see cref="ExportVfoxTomlViewModel"/> seeded with current installed SDKs and aliases.
    /// </summary>
    /// <returns>Configured dialog ViewModel.</returns>
    public ExportVfoxTomlViewModel CreateExportDialogViewModel()
        => new(
            _allSdks,
            _allAliases,
            _tomlGenerator,
            _filePickerService,
            _errorCodeLocalizer,
            _uiDispatcher,
            _taskDrawer);

    /// <summary>
    /// Records a localized completion banner after a successful <c>.vfox.toml</c> export.
    /// </summary>
    /// <param name="result">Persisted TOML generation outcome.</param>
    public void ReportExportSuccess(VfoxTomlGenerationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Status_TomlExported",
            $"Exported {result.ResolvedTools.Count} exact SDK versions to {result.TargetFilePath}.",
            result.ResolvedTools.Count,
            result.TargetFilePath);
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ApplyFilter();
    }

    partial void OnSelectedSdkChanged(VfoxInstalledSdk? value)
    {
        if (_isInitializing)
        {
            return;
        }

        VfoxTaskExecutionHelper.ReplaceCollection(
            SelectedSdkVersions,
            value?.Versions ?? []);
    }

    private bool CanLoad() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var (loadCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _loadCts,
            ref _loadVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _loadVersion))
            {
                IsLoading = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var probeResult = await _vfoxService.ProbeEnvironmentAsync(loadCts.Token).ConfigureAwait(false);
            if (!probeResult.TryGetSuccess(out var envInfo))
            {
                probeResult.TryGetFailure(out var probeFailure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed && version == Volatile.Read(ref _loadVersion))
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(probeFailure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            IReadOnlyList<VfoxInstalledSdk> sdks = [];
            IReadOnlyList<VfoxAliasEntry> aliases = [];
            WinRackFailure? inventoryFailure = null;

            if (!string.IsNullOrWhiteSpace(envInfo.ExecutablePath) && envInfo.IsVersionSupported)
            {
                var listResult = await _vfoxService.ListInstalledSdksAsync(loadCts.Token).ConfigureAwait(false);
                if (listResult.TryGetSuccess(out var loadedSdks))
                {
                    sdks = loadedSdks;
                }
                else if (listResult.TryGetFailure(out var listFail))
                {
                    inventoryFailure = listFail;
                }

                var aliasResult = await _vfoxService.ListAliasesAsync(null, loadCts.Token).ConfigureAwait(false);
                if (aliasResult.TryGetSuccess(out var loadedAliases))
                {
                    aliases = loadedAliases;
                }
            }

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    return;
                }

                ApplyEnvironment(envInfo);
                _allSdks = sdks;
                _allAliases = aliases;
                HasInstalledSdks = _allSdks.Count > 0;
                ApplyFilter();

                if (inventoryFailure.HasValue)
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(inventoryFailure.Value);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded reload or page unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _loadCts, loadCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _loadVersion))
                {
                    IsLoading = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanSwitchGlobal() => IsVfoxAvailable && !IsLoading;

    [RelayCommand(CanExecute = nameof(CanSwitchGlobal))]
    private async Task UseGlobalVersionAsync(
        VfoxSdkVersionInfo? versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo is null || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_UseGlobal",
            $"Activate global {versionInfo.SdkName}@{versionInfo.Version}",
            versionInfo.SdkName,
            versionInfo.Version);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UseGlobalVersionAsync(versionInfo.SdkName, versionInfo.Version, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox use -g {versionInfo.SdkName}@{versionInfo.Version}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            var messageKey = runOutcome.CommandResult?.EnvironmentBroadcastSucceeded == true
                ? "Sdks_Status_GlobalActivated"
                : "Sdks_Status_GlobalRestartNotice";
            var fallback = runOutcome.CommandResult?.EnvironmentBroadcastSucceeded == true
                ? $"Global {versionInfo.SdkName}@{versionInfo.Version} activated and WM_SETTINGCHANGE broadcast sent. Open new terminals for updates."
                : $"Global {versionInfo.SdkName}@{versionInfo.Version} activated. Restart existing shells (including CMD) to pick up changes.";
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                messageKey,
                fallback,
                versionInfo.SdkName,
                versionInfo.Version);
            InventoryChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    private bool CanClearGlobal() => IsVfoxAvailable && !IsLoading && SelectedSdk is { ActiveGlobalVersion.Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanClearGlobal))]
    private async Task UnuseGlobalVersionAsync(
        VfoxInstalledSdk? sdk,
        CancellationToken cancellationToken = default)
    {
        var targetSdk = sdk ?? SelectedSdk;
        if (targetSdk is null || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_UnuseGlobal",
            $"Clear global {targetSdk.SdkName}",
            targetSdk.SdkName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UnuseGlobalVersionAsync(targetSdk.SdkName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox unuse -g {targetSdk.SdkName}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_GlobalCleared",
                    $"Cleared global activation for {targetSdk.SdkName}.",
                    targetSdk.SdkName);
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    private bool CanRunDoctor() => IsVfoxAvailable && !IsDoctorRunning;

    [RelayCommand(CanExecute = nameof(CanRunDoctor))]
    private async Task RunDoctorAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var (doctorCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _doctorCts,
            ref _doctorVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _doctorVersion))
            {
                IsDoctorRunning = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        string[] ignoredSnapshot;
        lock (_syncLock)
        {
            ignoredSnapshot = _sessionIgnoredDoctorFindings.Count > 0
                ? [.. _sessionIgnoredDoctorFindings]
                : [];
        }

        try
        {
            var result = ignoredSnapshot.Length > 0
                ? await _vfoxService.RunDoctorAsync(ignoredSnapshot, doctorCts.Token).ConfigureAwait(false)
                : await _vfoxService.RunDoctorAsync(doctorCts.Token).ConfigureAwait(false);
            var conflictResult = _pathConflictAnalyzer is not null
                ? await _pathConflictAnalyzer.AnalyzeAsync(cancellationToken: doctorCts.Token).ConfigureAwait(false)
                : (WinRackResult<PathConflictAnalysisReport>?)null;

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _doctorVersion))
                {
                    return;
                }

                IReadOnlyList<PathShadowConflict> detectedConflicts = [];
                IReadOnlyList<EffectivePathDirectory> effectiveEntries = [];
                if (conflictResult is { } conflictOutcome && conflictOutcome.TryGetSuccess(out var conflictReport))
                {
                    detectedConflicts = conflictReport.Conflicts;
                    effectiveEntries = conflictReport.EffectivePathEntries;
                }

                VfoxTaskExecutionHelper.ReplaceCollection(PathConflicts, detectedConflicts);
                VfoxTaskExecutionHelper.ReplaceCollection(EffectivePathEntries, effectiveEntries);
                EffectivePathEntryCount = effectiveEntries.Count;
                PathConflictCount = detectedConflicts.Count(static c => !c.IsIgnoredByVfox);
                HasPathConflicts = detectedConflicts.Count > 0;

                if (!result.TryGetSuccess(out var report))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                VfoxTaskExecutionHelper.ReplaceCollection(DoctorIssues, report.Issues);
                DoctorIssueCount = report.Issues.Count(
                    static i => !i.Ignored && i.Severity is VfoxDoctorSeverity.Warning or VfoxDoctorSeverity.Error);
                HasDoctorReport = true;
                IsDoctorHealthy = report.Healthy && PathConflictCount == 0;
                HasAdoptableReceipts = report.Issues.Any(static i => !i.Ignored && i.RequiresAdopt);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded doctor run or page unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _doctorCts, doctorCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _doctorVersion))
                {
                    IsDoctorRunning = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanAdoptReceipts() => IsVfoxAvailable && !IsDoctorRunning && HasAdoptableReceipts;

    [RelayCommand(CanExecute = nameof(CanAdoptReceipts))]
    private async Task AdoptReceiptsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Task_AdoptReceipts", "Adopt vfox SDK receipts");
        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.AdoptDoctorReceiptsAsync(onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            "vfox doctor --adopt").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await RunDoctorAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Sdks_Status_ReceiptsAdopted",
                    "SDK installation receipts adopted.");
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    private bool CanReinstallDrift() => IsVfoxAvailable && !IsDoctorRunning;

    [RelayCommand(CanExecute = nameof(CanReinstallDrift))]
    private async Task ReinstallDriftedSdkAsync(
        VfoxDoctorIssue? issue,
        CancellationToken cancellationToken = default)
    {
        if (issue is null || _disposed)
        {
            return;
        }

        if (!issue.IsSdkDrift || string.IsNullOrWhiteSpace(issue.SdkName) || string.IsNullOrWhiteSpace(issue.Version))
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Sdks_Error_InvalidDriftTarget",
                        "Unable to identify SDK name and version for reinstall.");
                }
            }).ConfigureAwait(false);
            return;
        }

        var confirmed = await _dialogService.ShowConfirmationAsync(
            _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Confirm_ReinstallTitle", "Reinstall drifted SDK"),
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Confirm_ReinstallMessage",
                $"Reinstall {issue.SdkName}@{issue.Version} (--reinstall) to restore receipt consistency?",
                issue.SdkName,
                issue.Version),
            _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Confirm_ReinstallPrimaryAction", "Reinstall"),
            closeActionText: null,
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_ReinstallDrift",
            $"Reinstall {issue.SdkName}@{issue.Version}",
            issue.SdkName,
            issue.Version);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.InstallVersionAsync(issue.SdkName, issue.Version, reinstall: true, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox install --yes --reinstall {issue.SdkName}@{issue.Version}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await RunDoctorAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_DriftReinstalled",
                    $"Reinstalled {issue.SdkName}@{issue.Version}.",
                    issue.SdkName,
                    issue.Version);
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Formats a <c>vfox doctor --ignore</c> selector (<c>&lt;finding-id&gt;[:&lt;sdk&gt;[@&lt;version&gt;]]</c>)
    /// for <paramref name="issue"/>.
    /// </summary>
    /// <param name="issue">Diagnostic finding to mute for the current session.</param>
    /// <returns>Normalized selector token, or <see langword="null"/> when the finding has no code.</returns>
    public static string? BuildDoctorIgnoreSelector(VfoxDoctorIssue? issue)
    {
        if (issue is null || string.IsNullOrWhiteSpace(issue.Code))
        {
            return null;
        }

        var code = issue.Code.Trim();
        if (string.IsNullOrWhiteSpace(issue.SdkName))
        {
            return code;
        }

        var sdk = issue.SdkName.Trim();
        return string.IsNullOrWhiteSpace(issue.Version)
            ? $"{code}:{sdk}"
            : $"{code}:{sdk}@{issue.Version.Trim()}";
    }

    private bool CanMuteDoctorFinding() => IsVfoxAvailable && !IsDoctorRunning;

    [RelayCommand(CanExecute = nameof(CanMuteDoctorFinding))]
    private async Task MuteDoctorFindingForRunAsync(
        VfoxDoctorIssue? issue,
        CancellationToken cancellationToken = default)
    {
        var selector = BuildDoctorIgnoreSelector(issue);
        if (string.IsNullOrWhiteSpace(selector) || _disposed)
        {
            return;
        }

        int count;
        lock (_syncLock)
        {
            if (!_sessionIgnoredDoctorFindings.Contains(selector, StringComparer.OrdinalIgnoreCase))
            {
                _sessionIgnoredDoctorFindings.Add(selector);
            }

            count = _sessionIgnoredDoctorFindings.Count;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                SessionIgnoredDoctorFindingCount = count;
                ErrorBanner = null;
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_DoctorFindingMutedForRun",
                    $"Muted '{selector}' for this diagnostic session (--ignore).",
                    selector);
            }
        }).ConfigureAwait(false);

        await RunDoctorAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool CanClearSessionIgnoredDoctorFindings()
        => IsVfoxAvailable && !IsDoctorRunning && HasSessionIgnoredDoctorFindings;

    [RelayCommand(CanExecute = nameof(CanClearSessionIgnoredDoctorFindings))]
    private async Task ClearSessionIgnoredDoctorFindingsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        lock (_syncLock)
        {
            _sessionIgnoredDoctorFindings.Clear();
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                SessionIgnoredDoctorFindingCount = 0;
                ErrorBanner = null;
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Sdks_Status_DoctorSessionIgnoresCleared",
                    "Cleared temporary diagnostic ignores for this session.");
            }
        }).ConfigureAwait(false);

        await RunDoctorAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenConflictTarget(PathShadowConflict? conflict)
    {
        if (conflict is null || _navigationService is null)
        {
            return;
        }

        if (conflict.InvolvesWinRackRun)
        {
            _navigationService.NavigateTo(AppPageKey.Run, new RunNavigationRequest(SearchQuery: conflict.CommandName));
            return;
        }

        if (conflict.InvolvesScoop && !conflict.InvolvesVfox)
        {
            _navigationService.NavigateTo(
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Installed, SearchQuery: conflict.CommandName));
            return;
        }

        _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Settings));
    }

    private void ApplyEnvironment(VfoxEnvironmentInfo envInfo)
    {
        Environment = envInfo;
        var hasExecutable = !string.IsNullOrWhiteSpace(envInfo.ExecutablePath);
        IsVfoxMissing = !hasExecutable;
        IsVfoxVersionUnreadable = hasExecutable && envInfo.Version is null;
        IsVfoxTooOld = hasExecutable && envInfo.Version is not null && !envInfo.IsVersionSupported;
        IsVfoxAvailable = hasExecutable && envInfo.IsVersionSupported;
        IsScoopManaged = envInfo.IsScoopManaged;
        HasDualHomeNotice = envInfo.HasBothDotVfoxAndLegacyHome;
        VfoxHomeDisplay = string.IsNullOrWhiteSpace(envInfo.VfoxHome)
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Home_Unset", "Not configured")
            : envInfo.VfoxHome;

        if (!hasExecutable)
        {
            EnvironmentVersionBadgeText = string.Empty;
            EnvironmentSummaryText = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Env_Missing",
                "vfox executable not found.");
            return;
        }

        if (envInfo.Version is null)
        {
            EnvironmentVersionBadgeText = string.Empty;
            EnvironmentSummaryText = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Env_VersionUnreadable",
                $"Detected vfox at {envInfo.ExecutablePath}, but its version could not be determined.",
                envInfo.ExecutablePath!);
            return;
        }

        var versionText = envInfo.Version.ToString();
        EnvironmentVersionBadgeText = envInfo.IsVersionSupported ? $"vfox v{versionText}" : string.Empty;
        EnvironmentSummaryText = !envInfo.IsVersionSupported
            ? _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Env_TooOld",
                $"Detected vfox v{versionText}; vfox >= 1.1.0 is required.",
                versionText)
            : _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Env_Ready",
                $"vfox v{versionText} ({envInfo.ExecutablePath})",
                versionText,
                envInfo.ExecutablePath!);
    }

    private void ApplyFilter()
    {
        var previousSelectedName = SelectedSdk?.SdkName;
        var pendingName = _pendingSdkSelection;
        var query = SearchQuery.Trim();

        IEnumerable<VfoxInstalledSdk> filtered = string.IsNullOrEmpty(query)
            ? _allSdks
            : _allSdks.Where(sdk =>
                sdk.SdkName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                sdk.Versions.Any(v => v.Version.Contains(query, StringComparison.OrdinalIgnoreCase)));

        VfoxTaskExecutionHelper.ReplaceCollection(FilteredSdks, filtered);
        IsEmptyInventory = FilteredSdks.Count == 0;

        var pendingMatch = pendingName is not null
            ? FilteredSdks.FirstOrDefault(s => string.Equals(s.SdkName, pendingName, StringComparison.OrdinalIgnoreCase))
            : null;
        if (pendingMatch is not null)
        {
            _pendingSdkSelection = null;
            SelectedSdk = pendingMatch;
            return;
        }

        var restored = previousSelectedName is not null
            ? FilteredSdks.FirstOrDefault(s => string.Equals(s.SdkName, previousSelectedName, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedSdk = restored ?? FilteredSdks.FirstOrDefault();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _loadCts);
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _doctorCts);
    }
}
