using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// Filters installed Scoop packages by installation scope.
/// </summary>
public enum ScoopScopeFilter
{
    /// <summary>
    /// Display both user and global Scoop packages.
    /// </summary>
    All = 0,

    /// <summary>
    /// Display only user-scoped Scoop packages.
    /// </summary>
    User = 1,

    /// <summary>
    /// Display only global-scoped Scoop packages.
    /// </summary>
    Global = 2,
}

/// <summary>
/// Filters installed Scoop packages by lifecycle status pill.
/// </summary>
public enum AppsInstalledStatusFilter
{
    /// <summary>
    /// Display all installed packages regardless of update/hold/health state.
    /// </summary>
    All = 0,

    /// <summary>
    /// Display only healthy, unheld packages with newer local catalog versions.
    /// </summary>
    Updates = 1,

    /// <summary>
    /// Display only packages pinned via <c>scoop hold</c>.
    /// </summary>
    Held = 2,

    /// <summary>
    /// Display only broken packages with missing or invalid metadata.
    /// </summary>
    Broken = 3,
}

/// <summary>
/// ViewModel driving the Installed Scoop Apps page, including search/scope/status filtering,
/// template-rendered post-install notes, Win+R shortcut linkage, and lifecycle operations via <see cref="TaskDrawerViewModel"/>.
/// </summary>
public sealed partial class AppsInstalledViewModel : ObservableObject, IDisposable
{
    private readonly ScoopWorkspaceStore _workspaceStore;
    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<bool> _isProcessElevated;
    private readonly IShortcutCatalogService? _shortcutCatalogService;
    private readonly INavigationService? _navigationService;
    private readonly IAppUpdateCoordinator? _updateCoordinator;
    private readonly IDetachedSelfUpdateLauncher? _selfUpdateLauncher;
    private readonly IAppLifetimeService? _appLifetimeService;
    private readonly bool _isInitializing;

    private IReadOnlyList<ScoopInstalledApp> _allInstalled = [];
    private IReadOnlyList<ShortcutEntry> _shortcutEntries = [];
    private ScoopWorkspaceSnapshot? _lastAppliedSnapshot;
    private ScoopRootResolution? _snapshotRoots;
    private DetachedSelfUpdateEligibility? _selfUpdateEligibility;
    private string? _pendingPackageSelection;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="AppsInstalledViewModel"/>.
    /// </summary>
    /// <param name="workspaceStore">Cached Scoop workspace state provider.</param>
    /// <param name="commandExecutor">Scoop CLI executor.</param>
    /// <param name="settingsStore">Settings persistence store providing <c>customScoopRoot</c>.</param>
    /// <param name="scoopPathResolver">Scoop root path resolver verifying active target identity.</param>
    /// <param name="taskDrawer">Bottom task output drawer ViewModel.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="shellLauncher">Shell folder and URL launcher.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="isProcessElevated">Optional privilege probe returning whether the current session is elevated.</param>
    /// <param name="shortcutCatalogService">Optional Win+R shortcut catalog service for displaying bound aliases.</param>
    /// <param name="navigationService">Optional navigation service for jumping to the Run shortcut page.</param>
    /// <param name="updateCoordinator">Optional GUI-only P1 running-app update coordinator.</param>
    /// <param name="selfUpdateLauncher">Optional GUI-only P2 detached Scoop self-update launcher.</param>
    /// <param name="appLifetimeService">Optional host lifetime bridge for graceful exit after detached self-update launch.</param>
    public AppsInstalledViewModel(
        ScoopWorkspaceStore workspaceStore,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        Func<bool>? isProcessElevated = null,
        IShortcutCatalogService? shortcutCatalogService = null,
        INavigationService? navigationService = null,
        IAppUpdateCoordinator? updateCoordinator = null,
        IDetachedSelfUpdateLauncher? selfUpdateLauncher = null,
        IAppLifetimeService? appLifetimeService = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceStore);
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _workspaceStore = workspaceStore;
        _commandExecutor = commandExecutor;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _isProcessElevated = isProcessElevated ?? (static () => Environment.IsPrivilegedProcess);
        _shortcutCatalogService = shortcutCatalogService;
        _navigationService = navigationService;
        _updateCoordinator = updateCoordinator;
        _selfUpdateLauncher = selfUpdateLauncher;
        _appLifetimeService = appLifetimeService;

        _isInitializing = true;
        SearchQuery = string.Empty;
        ScopeFilter = ScoopScopeFilter.All;
        StatusFilter = AppsInstalledStatusFilter.All;
        SelectedApp = null;
        IsLoading = false;
        ErrorBanner = null;
        HasInvalidCustomScoopRoot = false;
        TotalAppsCount = 0;
        UpdatableAppsCount = 0;
        HeldAppsCount = 0;
        BrokenAppsCount = 0;
        SelectedAppShortcutAlias = null;
        SelectedAppShortcutAliasId = null;
        HasSelectedAppShortcut = false;
        IsSelectedAppSelfUpdateEligible = false;
        _isInitializing = false;

        _workspaceStore.WorkspaceUpdated += OnWorkspaceUpdated;
        if (_workspaceStore.CurrentSnapshot is { } initialSnapshot)
        {
            ApplySnapshot(initialSnapshot);
        }
    }

    /// <summary>
    /// Gets the filtered list of installed Scoop packages bound to the UI list.
    /// </summary>
    public ObservableCollection<ScoopInstalledApp> FilteredApps { get; } = [];

    /// <summary>
    /// Gets the expanded manifest notes lines for <see cref="SelectedApp"/>.
    /// </summary>
    public ObservableCollection<string> SelectedAppNotes { get; } = [];

    /// <summary>
    /// Gets or sets the search query filtering installed app names, descriptions, and buckets.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the active Scoop installation scope filter.
    /// </summary>
    [ObservableProperty]
    public partial ScoopScopeFilter ScopeFilter { get; set; }

    /// <summary>
    /// Gets or sets the active lifecycle status filter pill.
    /// </summary>
    [ObservableProperty]
    public partial AppsInstalledStatusFilter StatusFilter { get; set; }

    /// <summary>
    /// Gets or sets the currently selected installed app in the list.
    /// </summary>
    [ObservableProperty]
    public partial ScoopInstalledApp? SelectedApp { get; set; }

    /// <summary>
    /// Gets a value indicating whether a workspace scan is in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets an error banner message when Scoop root resolution or a command fails.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether configured <c>customScoopRoot</c> blocked Scoop discovery.
    /// </summary>
    [ObservableProperty]
    public partial bool HasInvalidCustomScoopRoot { get; set; }

    /// <summary>
    /// Gets the total installed Scoop application count across User and Global scopes.
    /// </summary>
    [ObservableProperty]
    public partial int TotalAppsCount { get; set; }

    /// <summary>
    /// Gets the count of unheld Scoop applications with newer local catalog versions.
    /// </summary>
    [ObservableProperty]
    public partial int UpdatableAppsCount { get; set; }

    /// <summary>
    /// Gets the count of Scoop applications currently pinned via <c>scoop hold</c>.
    /// </summary>
    [ObservableProperty]
    public partial int HeldAppsCount { get; set; }

    /// <summary>
    /// Gets the count of broken Scoop applications.
    /// </summary>
    [ObservableProperty]
    public partial int BrokenAppsCount { get; set; }

    /// <summary>
    /// Gets the Win+R alias bound to <see cref="SelectedApp"/>, if any.
    /// </summary>
    [ObservableProperty]
    public partial string? SelectedAppShortcutAlias { get; set; }

    /// <summary>
    /// Gets the shortcut catalog entry identifier bound to <see cref="SelectedApp"/>, if any.
    /// </summary>
    [ObservableProperty]
    public partial string? SelectedAppShortcutAliasId { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedApp"/> currently has a bound Win+R shortcut.
    /// </summary>
    [ObservableProperty]
    public partial bool HasSelectedAppShortcut { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedApp"/> is a Scoop-managed <c>winrack</c> installation
    /// with an available update eligible for P2 detached self-update.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelectedAppSelfUpdateEligible { get; set; }

    /// <summary>
    /// Applies a typed deep-link navigation payload (update filter, search query, or pre-selected package).
    /// </summary>
    /// <param name="request">Deep-link payload forwarded from Overview or Ctrl+K search.</param>
    public void ApplyNavigationRequest(AppsNavigationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.FilterUpdatesOnly)
        {
            StatusFilter = AppsInstalledStatusFilter.Updates;
        }
        else if (!string.IsNullOrWhiteSpace(request.SelectedPackageName))
        {
            StatusFilter = AppsInstalledStatusFilter.All;
        }

        if (request.SearchQuery is not null)
        {
            SearchQuery = request.SearchQuery;
        }

        if (!string.IsNullOrWhiteSpace(request.SelectedPackageName))
        {
            _pendingPackageSelection = request.SelectedPackageName.Trim();
            ApplyFilter();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _workspaceStore.WorkspaceUpdated -= OnWorkspaceUpdated;
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (!_isInitializing)
        {
            ApplyFilter();
        }
    }

    partial void OnScopeFilterChanged(ScoopScopeFilter value)
    {
        if (!_isInitializing)
        {
            ApplyFilter();
        }
    }

    partial void OnStatusFilterChanged(AppsInstalledStatusFilter value)
    {
        if (!_isInitializing)
        {
            ApplyFilter();
        }
    }

    partial void OnSelectedAppChanged(ScoopInstalledApp? value)
    {
        if (!_isInitializing)
        {
            UpdateSelectedAppNotes(value);
            UpdateSelectedAppShortcutBinding(value);
            UpdateSelectedAppSelfUpdateState(value);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await RefreshShortcutsBestEffortAsync(cancellationToken).ConfigureAwait(false);
        await RefreshSelfUpdateEligibilityBestEffortAsync(cancellationToken).ConfigureAwait(false);
        await ScoopCommandTaskRunner.RefreshAsync(
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            forceRefreshCatalog: false,
            loading => IsLoading = loading,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildUpdateArgs();
        var title = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Task_CheckUpdatesTitle",
            "Checking Scoop buckets for updates");
        _ = await ScoopCommandTaskRunner.ExecuteWriteAndRefreshAsync(
            _taskDrawer,
            _commandExecutor,
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            title,
            argsResult,
            refreshAfterSuccess: true,
            forceRefreshCatalog: true,
            () => _disposed,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task TriggerSelfUpdateAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
    {
        if (_selfUpdateLauncher is null)
        {
            return;
        }

        var target = app ?? SelectedApp;
        _ = await SelfUpdateDialogRunner.TryPromptAndLaunchAsync(
            _selfUpdateLauncher,
            _dialogService,
            _taskDrawer,
            _appLifetimeService,
            _errorCodeLocalizer,
            _uiDispatcher,
            error => ErrorBanner = error,
            currentVersion: target?.Version,
            latestVersion: target?.LatestVersion,
            cachedEligibility: _selfUpdateEligibility,
            currentExecutablePath: null,
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UpdateAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
    {
        if (app is null)
        {
            return;
        }

        if (string.Equals(app.Name, "winrack", StringComparison.OrdinalIgnoreCase) && _selfUpdateLauncher is not null)
        {
            var eligibility = await ResolveSelfUpdateEligibilityAsync(cancellationToken).ConfigureAwait(false);
            if (eligibility?.IsEligible == true)
            {
                _ = await SelfUpdateDialogRunner.TryPromptAndLaunchAsync(
                    _selfUpdateLauncher,
                    _dialogService,
                    _taskDrawer,
                    _appLifetimeService,
                    _errorCodeLocalizer,
                    _uiDispatcher,
                    error => ErrorBanner = error,
                    currentVersion: app.Version,
                    latestVersion: app.LatestVersion,
                    cachedEligibility: eligibility,
                    currentExecutablePath: null,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (_updateCoordinator is not null)
        {
            var analyzeResult = await _updateCoordinator.AnalyzeUpdateBatchAsync([app.Name], cancellationToken)
                .ConfigureAwait(false);
            if (!analyzeResult.TryGetSuccess(out var plan))
            {
                analyzeResult.TryGetFailure(out var failure);
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                    .ConfigureAwait(false);
                return;
            }

            if (plan.OccupiedApps.Count > 0)
            {
                var updated = await PresentOccupiedAppsDialogAsync(
                    safeUpdatedApps: [],
                    plan.OccupiedApps,
                    containsWinRackSelf: false,
                    cancellationToken).ConfigureAwait(false);
                if (updated)
                {
                    await RefreshWorkspaceBestEffortAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }
        }

        var argsResult = ScoopCommandBuilder.BuildUpdateArgs(app.Name, global: app.Scope == ScoopScope.Global);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_UpdateAppTitle", $"Updating {app.Name}", app.Name);
        await ExecuteValidatedScoopCommandAsync(
            title,
            argsResult,
            refreshAfterSuccess: true,
            BuildRootExpectation(app.Scope),
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UpdateAllAppsAsync(CancellationToken cancellationToken = default)
    {
        if (_updateCoordinator is not null &&
            await TryExecuteCoordinatedBulkUpdateAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var bulkPlan = await TryBuildBulkUpdatePlanAsync(cancellationToken).ConfigureAwait(false);
        if (!bulkPlan.ShouldExecute)
        {
            return;
        }

        var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Task_UpdateAllTitle", "Updating all Scoop apps");
        _ = await ScoopCommandTaskRunner.ExecuteWriteSequenceAndRefreshAsync(
            _taskDrawer,
            _commandExecutor,
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            title,
            bulkPlan.Commands,
            refreshAfterSuccess: true,
            forceRefreshCatalog: false,
            () => _disposed,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken,
            bulkPlan.RootExpectation).ConfigureAwait(false);
    }

    private async Task<bool> TryExecuteCoordinatedBulkUpdateAsync(CancellationToken cancellationToken)
    {
        var updatableUser = _allInstalled
            .Where(static app => app.Scope == ScoopScope.User && !app.IsBroken && !app.IsHeld && app.HasUpdate)
            .ToArray();
        var updatableGlobal = _allInstalled
            .Where(static app => app.Scope == ScoopScope.Global && !app.IsBroken && !app.IsHeld && app.HasUpdate)
            .ToArray();

        if (updatableUser.Length == 0 && updatableGlobal.Length == 0)
        {
            return false;
        }

        var selectedCandidates = await SelectCoordinatedBulkCandidatesAsync(updatableUser, updatableGlobal, cancellationToken)
            .ConfigureAwait(false);
        if (selectedCandidates is null)
        {
            return true;
        }

        if (selectedCandidates.Count == 0)
        {
            return false;
        }

        var candidateNames = selectedCandidates.Select(static app => app.Name).ToArray();
        var analyzeResult = await _updateCoordinator!
            .AnalyzeUpdateBatchAsync(candidateNames, cancellationToken)
            .ConfigureAwait(false);
        if (!analyzeResult.TryGetSuccess(out var plan))
        {
            analyzeResult.TryGetFailure(out var failure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
            return true;
        }

        var safeUpdatedApps = await ExecuteIdleBatchUpdatesAsync(plan.ReadyToUpdateApps, selectedCandidates, cancellationToken)
            .ConfigureAwait(false);

        var occupiedUpdated = false;
        if (plan.OccupiedApps.Count > 0)
        {
            occupiedUpdated = await PresentOccupiedAppsDialogAsync(
                safeUpdatedApps,
                plan.OccupiedApps,
                plan.ContainsWinRackSelf,
                cancellationToken).ConfigureAwait(false);
        }

        if (safeUpdatedApps.Count > 0 || occupiedUpdated)
        {
            await RefreshWorkspaceBestEffortAsync(cancellationToken).ConfigureAwait(false);
        }

        if (plan.ContainsWinRackSelf && _selfUpdateLauncher is not null)
        {
            var winRackApp = selectedCandidates.FirstOrDefault(
                static app => string.Equals(app.Name, "winrack", StringComparison.OrdinalIgnoreCase));
            var eligibility = await ResolveSelfUpdateEligibilityAsync(cancellationToken).ConfigureAwait(false);
            if (eligibility?.IsEligible == true)
            {
                _ = await SelfUpdateDialogRunner.TryPromptAndLaunchAsync(
                    _selfUpdateLauncher,
                    _dialogService,
                    _taskDrawer,
                    _appLifetimeService,
                    _errorCodeLocalizer,
                    _uiDispatcher,
                    error => ErrorBanner = error,
                    currentVersion: winRackApp?.Version,
                    latestVersion: winRackApp?.LatestVersion,
                    cachedEligibility: eligibility,
                    currentExecutablePath: null,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task<List<ScoopInstalledApp>?> SelectCoordinatedBulkCandidatesAsync(
        ScoopInstalledApp[] updatableUser,
        ScoopInstalledApp[] updatableGlobal,
        CancellationToken cancellationToken)
    {
        if (ScopeFilter == ScoopScopeFilter.User)
        {
            return [.. updatableUser];
        }

        if (ScopeFilter == ScoopScopeFilter.Global)
        {
            if (updatableGlobal.Length == 0)
            {
                return [];
            }

            if (!_isProcessElevated())
            {
                var deniedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Apps_GlobalUpdateRequiresElevation",
                    "Updating global Scoop packages requires running WinRack or an external terminal as Administrator.");
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = deniedMessage).ConfigureAwait(false);
                return null;
            }

            return [.. updatableGlobal];
        }

        var candidates = new List<ScoopInstalledApp>(updatableUser);
        if (updatableGlobal.Length == 0)
        {
            return candidates;
        }

        if (_isProcessElevated())
        {
            candidates.AddRange(updatableGlobal);
            return candidates;
        }

        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_UpdateAllUserOnly_Title",
            "Global Scoop updates require Administrator");
        var confirmMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Dialog_UpdateAllUserOnly_Message",
            "Global Scoop packages cannot be updated without Administrator privileges. Update user-scoped Scoop apps only?");
        var updateUserOnly = await _dialogService
            .ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
            .ConfigureAwait(false);
        return updateUserOnly ? candidates : null;
    }

    private async Task<List<string>> ExecuteIdleBatchUpdatesAsync(
        IReadOnlyList<string> readyToUpdateApps,
        IReadOnlyList<ScoopInstalledApp> candidates,
        CancellationToken cancellationToken)
    {
        var safeUpdatedApps = new List<string>();
        if (readyToUpdateApps.Count == 0 || _updateCoordinator is null)
        {
            return safeUpdatedApps;
        }

        var candidateLookup = candidates
            .GroupBy(static app => app.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        var userIdleApps = readyToUpdateApps
            .Where(name => !candidateLookup.TryGetValue(name, out var app) || app.Scope == ScoopScope.User)
            .ToArray();
        var globalIdleApps = readyToUpdateApps
            .Where(name => candidateLookup.TryGetValue(name, out var app) && app.Scope == ScoopScope.Global)
            .ToArray();

        var taskTitle = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Task_UpdateIdleBatchTitle",
            $"Updating {readyToUpdateApps.Count} idle Scoop app(s)",
            readyToUpdateApps.Count);
        var commandSummary = string.Join(" && ", readyToUpdateApps.Select(static name => $"scoop update {name}"));

        List<string> failedAppNames = [];
        var taskOutcome = await _taskDrawer.RunTaskAsync(
            taskTitle,
            commandSummary,
            async (onLine, ct) =>
            {
                if (userIdleApps.Length > 0)
                {
                    var idleResult = await _updateCoordinator
                        .ExecuteIdleUpdatesAsync(userIdleApps, onLine, ct)
                        .ConfigureAwait(false);
                    if (!idleResult.TryGetSuccess(out var batch))
                    {
                        idleResult.TryGetFailure(out var failure);
                        return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
                    }

                    safeUpdatedApps.AddRange(batch.SucceededApps);
                    failedAppNames.AddRange(batch.FailedApps.Keys);
                }

                if (globalIdleApps.Length > 0)
                {
                    var settingsResult = await ScoopCommandTaskRunner
                        .LoadActiveSettingsAsync(_settingsStore, ct)
                        .ConfigureAwait(false);
                    if (!settingsResult.TryGetSuccess(out var settings))
                    {
                        settingsResult.TryGetFailure(out var settingsFailure);
                        return WinRackResult.Fail(settingsFailure.Code, settingsFailure.Detail, settingsFailure.Parameters);
                    }

                    foreach (var globalName in globalIdleApps)
                    {
                        var argsRes = ScoopCommandBuilder.BuildUpdateArgs(globalName, global: true);
                        if (!argsRes.TryGetSuccess(out var args))
                        {
                            failedAppNames.Add(globalName);
                            continue;
                        }

                        var execRes = await _commandExecutor.ExecuteAsync(
                            args,
                            new ScoopCommandExecutionOptions
                            {
                                IsWriteOperation = true,
                                Settings = settings,
                                OnOutputLine = onLine,
                            },
                            ct).ConfigureAwait(false);
                        if (execRes.TryGetSuccess(out var completed) && completed.ExitCode == 0)
                        {
                            safeUpdatedApps.Add(globalName);
                        }
                        else
                        {
                            failedAppNames.Add(globalName);
                        }
                    }
                }

                return WinRackResult.Ok();
            },
            cancellationToken).ConfigureAwait(false);

        if (taskOutcome.TryGetFailure(out var taskFailure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(taskFailure))
                .ConfigureAwait(false);
        }
        else if (failedAppNames.Count > 0)
        {
            var failedList = string.Join(", ", failedAppNames);
            var partialMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Apps_IdleBatchPartialFailure",
                $"Some idle apps failed to update: {failedList}.",
                failedList);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = partialMessage).ConfigureAwait(false);
        }

        return safeUpdatedApps;
    }

    private async Task<bool> PresentOccupiedAppsDialogAsync(
        IReadOnlyList<string> safeUpdatedApps,
        IReadOnlyList<RunningAppOccupancy> occupiedApps,
        bool containsWinRackSelf,
        CancellationToken cancellationToken)
    {
        if (_updateCoordinator is null || occupiedApps.Count == 0)
        {
            return false;
        }

        var items = occupiedApps
            .Select(occ =>
            {
                var matchedApp = _allInstalled.FirstOrDefault(a =>
                    string.Equals(a.Name, occ.AppName, StringComparison.OrdinalIgnoreCase) &&
                    (a.Scope == ScoopScope.Global) == occ.IsGlobalScope)
                    ?? _allInstalled.FirstOrDefault(a =>
                        string.Equals(a.Name, occ.AppName, StringComparison.OrdinalIgnoreCase));

                return new OccupiedAppUpdateItemViewModel(
                    occ,
                    matchedApp?.Version,
                    matchedApp?.LatestVersion,
                    _errorCodeLocalizer.Localization);
            })
            .ToArray();

        var dialogVm = new RunningAppsUpdateDialogViewModel(
            _updateCoordinator,
            safeUpdatedApps,
            items,
            containsWinRackSelf,
            _errorCodeLocalizer,
            _uiDispatcher);

        _ = await _dialogService
            .ShowCustomDialogAsync<bool>(dialogVm, cancellationToken)
            .ConfigureAwait(false);

        return dialogVm.AnyAppUpdated;
    }

    private async Task RefreshWorkspaceBestEffortAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ScoopCommandTaskRunner.RefreshAsync(
                _workspaceStore,
                _settingsStore,
                _uiDispatcher,
                _errorCodeLocalizer,
                forceRefreshCatalog: false,
                loading => IsLoading = loading,
                error => ErrorBanner = error,
                ApplySnapshot,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload.
        }
    }

    private async Task RefreshSelfUpdateEligibilityBestEffortAsync(CancellationToken cancellationToken)
    {
        if (_selfUpdateLauncher is null)
        {
            return;
        }

        var eligibility = await ResolveSelfUpdateEligibilityAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                _selfUpdateEligibility = eligibility;
                UpdateSelectedAppSelfUpdateState(SelectedApp);
            }
        }).ConfigureAwait(false);
    }

    private async Task<DetachedSelfUpdateEligibility?> ResolveSelfUpdateEligibilityAsync(CancellationToken cancellationToken)
    {
        if (_selfUpdateLauncher is null)
        {
            return null;
        }

        try
        {
            var result = await _selfUpdateLauncher
                .CheckEligibilityAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return result.TryGetSuccess(out var eligibility) ? eligibility : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private void UpdateSelectedAppSelfUpdateState(ScoopInstalledApp? app)
    {
        IsSelectedAppSelfUpdateEligible = app is not null &&
            string.Equals(app.Name, "winrack", StringComparison.OrdinalIgnoreCase) &&
            app.HasUpdate &&
            _selfUpdateEligibility?.IsEligible == true;
    }

    private async Task<(bool ShouldExecute, List<IReadOnlyList<string>> Commands, ScoopRootExpectation? RootExpectation)> TryBuildBulkUpdatePlanAsync(
        CancellationToken cancellationToken)
    {
        var empty = new List<IReadOnlyList<string>>();
        var globalApps = _allInstalled
            .Where(static app => app.Scope == ScoopScope.Global && !app.IsBroken)
            .ToArray();

        if (ScopeFilter == ScoopScopeFilter.User)
        {
            var userOnlyCommands = await TryMaterializeUpdateCommandsAsync([ScoopCommandBuilder.BuildUpdateArgs(updateAll: true, global: false)])
                .ConfigureAwait(false);
            return userOnlyCommands is null
                ? (false, empty, null)
                : (true, userOnlyCommands, null);
        }

        if (ScopeFilter == ScoopScopeFilter.Global)
        {
            if (globalApps.Length == 0)
            {
                return (false, empty, null);
            }

            if (!_isProcessElevated())
            {
                var deniedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Apps_GlobalUpdateRequiresElevation",
                    "Updating global Scoop packages requires running WinRack or an external terminal as Administrator.");
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = deniedMessage).ConfigureAwait(false);
                return (false, empty, null);
            }

            var globalRequests = globalApps
                .Select(static app => ScoopCommandBuilder.BuildUpdateArgs(app.Name, global: true))
                .ToArray();
            var globalCommands = await TryMaterializeUpdateCommandsAsync(globalRequests).ConfigureAwait(false);
            return globalCommands is null
                ? (false, empty, null)
                : (true, globalCommands, BuildRootExpectation(ScoopScope.Global));
        }

        var requests = new List<WinRackResult<IReadOnlyList<string>>>
        {
            ScoopCommandBuilder.BuildUpdateArgs(updateAll: true, global: false),
        };

        if (globalApps.Length > 0)
        {
            if (_isProcessElevated())
            {
                foreach (var globalApp in globalApps)
                {
                    requests.Add(ScoopCommandBuilder.BuildUpdateArgs(globalApp.Name, global: true));
                }
            }
            else
            {
                var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Dialog_UpdateAllUserOnly_Title",
                    "Global Scoop updates require Administrator");
                var confirmMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Dialog_UpdateAllUserOnly_Message",
                    "Global Scoop packages cannot be updated without Administrator privileges. Update user-scoped Scoop apps only?");
                var updateUserOnly = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
                    .ConfigureAwait(false);
                if (!updateUserOnly)
                {
                    return (false, empty, null);
                }
            }
        }

        var commands = await TryMaterializeUpdateCommandsAsync(requests).ConfigureAwait(false);
        return commands is null ? (false, empty, null) : (true, commands, null);
    }

    private async Task<List<IReadOnlyList<string>>?> TryMaterializeUpdateCommandsAsync(
        IReadOnlyList<WinRackResult<IReadOnlyList<string>>> requests)
    {
        var commands = new List<IReadOnlyList<string>>(requests.Count);
        foreach (var request in requests)
        {
            if (!request.TryGetSuccess(out var args))
            {
                request.TryGetFailure(out var failure);
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                    .ConfigureAwait(false);
                return null;
            }

            commands.Add(args);
        }

        return commands;
    }

    [RelayCommand]
    private Task UninstallAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
        => UninstallCoreAsync(app, purge: false, cancellationToken);

    [RelayCommand]
    private Task PurgeUninstallAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
        => UninstallCoreAsync(app, purge: true, cancellationToken);

    private async Task UninstallCoreAsync(
        ScoopInstalledApp? app,
        bool purge,
        CancellationToken cancellationToken)
    {
        if (app is null)
        {
            return;
        }

        var confirmTitle = purge
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_PurgeUninstallConfirm_Title", "Uninstall and purge persistent data")
            : _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_UninstallConfirm_Title", "Uninstall Scoop package");
        var confirmMessage = purge
            ? _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_PurgeUninstallConfirm_Message",
                $"Uninstall '{app.Name}' and permanently delete its persisted user data folder?",
                app.Name)
            : _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_UninstallConfirm_Message",
                $"Uninstall '{app.Name}' from Scoop?",
                app.Name);

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var argsResult = ScoopCommandBuilder.BuildUninstallArgs(app.Name, global: app.Scope == ScoopScope.Global, purge: purge);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_UninstallAppTitle", $"Uninstalling {app.Name}", app.Name);
        await ExecuteValidatedScoopCommandAsync(
            title,
            argsResult,
            refreshAfterSuccess: true,
            BuildRootExpectation(app.Scope),
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task HoldAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
    {
        if (app is null)
        {
            return Task.CompletedTask;
        }

        var argsResult = ScoopCommandBuilder.BuildHoldArgs(app.Name, hold: true, global: app.Scope == ScoopScope.Global);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_HoldAppTitle", $"Holding {app.Name}", app.Name);
        return ExecuteValidatedScoopCommandAsync(
            title,
            argsResult,
            refreshAfterSuccess: true,
            BuildRootExpectation(app.Scope),
            cancellationToken);
    }

    [RelayCommand]
    private Task UnholdAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
    {
        if (app is null)
        {
            return Task.CompletedTask;
        }

        var argsResult = ScoopCommandBuilder.BuildHoldArgs(app.Name, hold: false, global: app.Scope == ScoopScope.Global);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_UnholdAppTitle", $"Unholding {app.Name}", app.Name);
        return ExecuteValidatedScoopCommandAsync(
            title,
            argsResult,
            refreshAfterSuccess: true,
            BuildRootExpectation(app.Scope),
            cancellationToken);
    }

    [RelayCommand]
    private void OpenAppDirectory(ScoopInstalledApp? app)
    {
        var candidate = app?.CurrentDirectory ?? app?.AppDirectory;
        if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var safeDirectory))
        {
            _shellLauncher.RevealInExplorer(safeDirectory);
        }
    }

    [RelayCommand]
    private void OpenAppPersistDirectory(ScoopInstalledApp? app)
    {
        if (LocalPathGuard.TryNormalizeLocalPath(app?.PersistDirectory, out var safeDirectory))
        {
            _shellLauncher.RevealInExplorer(safeDirectory);
        }
    }

    [RelayCommand]
    private void OpenHomepage(ScoopInstalledApp? app)
        => _shellLauncher.TryOpenExternalHttpUri(app?.Homepage);

    [RelayCommand]
    private void ManageShortcut(ScoopInstalledApp? app)
    {
        if (app is null || _navigationService is null)
        {
            return;
        }

        _navigationService.NavigateTo(
            AppPageKey.Run,
            new RunNavigationRequest(
                SearchQuery: HasSelectedAppShortcut ? null : app.Name,
                SelectedAliasId: SelectedAppShortcutAliasId));
    }

    private async Task RefreshShortcutsBestEffortAsync(CancellationToken cancellationToken)
    {
        if (_shortcutCatalogService is null)
        {
            return;
        }

        try
        {
            var result = await _shortcutCatalogService.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (result.TryGetSuccess(out var loaded))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        _shortcutEntries = loaded.Document.Items;
                        UpdateSelectedAppShortcutBinding(SelectedApp);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload.
        }
    }

    private ScoopRootExpectation? BuildRootExpectation(ScoopScope scope)
    {
        var expectedRoot = scope == ScoopScope.Global
            ? _snapshotRoots?.GlobalRoot
            : _snapshotRoots?.UserRoot;

        return string.IsNullOrWhiteSpace(expectedRoot)
            ? null
            : new ScoopRootExpectation(_scoopPathResolver, scope, expectedRoot);
    }

    private async Task ExecuteValidatedScoopCommandAsync(
        string taskTitle,
        WinRackResult<IReadOnlyList<string>> argsResult,
        bool refreshAfterSuccess,
        ScoopRootExpectation? rootExpectation,
        CancellationToken cancellationToken)
        => _ = await ScoopCommandTaskRunner.ExecuteWriteAndRefreshAsync(
            _taskDrawer,
            _commandExecutor,
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            taskTitle,
            argsResult,
            refreshAfterSuccess,
            forceRefreshCatalog: false,
            () => _disposed,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken,
            rootExpectation).ConfigureAwait(false);

    private void OnWorkspaceUpdated(object? sender, ScoopWorkspaceSnapshot snapshot)
        => ScoopCommandTaskRunner.DispatchSnapshotIfAlive(
            _uiDispatcher,
            () => _disposed,
            ApplySnapshot,
            snapshot);

    private void ApplySnapshot(ScoopWorkspaceSnapshot snapshot)
    {
        if (ReferenceEquals(snapshot, _lastAppliedSnapshot))
        {
            return;
        }

        _lastAppliedSnapshot = snapshot;
        _snapshotRoots = snapshot.Roots;
        _allInstalled = snapshot.InstalledApps;
        TotalAppsCount = _allInstalled.Count;
        UpdatableAppsCount = _allInstalled.Count(static a => a.HasUpdate);
        HeldAppsCount = _allInstalled.Count(static a => a.IsHeld);
        BrokenAppsCount = _allInstalled.Count(static a => a.IsBroken);

        if (snapshot.RootResolutionFailure is { } rootFailure)
        {
            HasInvalidCustomScoopRoot = true;
            ErrorBanner = _errorCodeLocalizer.FormatFailure(rootFailure);
        }
        else
        {
            HasInvalidCustomScoopRoot = false;
            ErrorBanner = null;
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var previousSelectedKey = SelectedApp is null ? null : $"{SelectedApp.Scope}:{SelectedApp.Name}";
        var pendingName = _pendingPackageSelection;
        var query = SearchQuery.Trim();

        var nextItems = new List<ScoopInstalledApp>(_allInstalled.Count);
        ScoopInstalledApp? pendingMatch = null;
        ScoopInstalledApp? restoredSelection = null;

        foreach (var app in _allInstalled)
        {
            if (ScopeFilter == ScoopScopeFilter.User && app.Scope != ScoopScope.User)
            {
                continue;
            }

            if (ScopeFilter == ScoopScopeFilter.Global && app.Scope != ScoopScope.Global)
            {
                continue;
            }

            if (!MatchesStatusFilter(app, StatusFilter))
            {
                continue;
            }

            if (query.Length > 0 && !MatchesQuery(app, query))
            {
                continue;
            }

            nextItems.Add(app);

            if (pendingName is not null &&
                string.Equals(app.Name, pendingName, StringComparison.OrdinalIgnoreCase))
            {
                pendingMatch = app;
            }

            if (previousSelectedKey is not null &&
                string.Equals($"{app.Scope}:{app.Name}", previousSelectedKey, StringComparison.OrdinalIgnoreCase))
            {
                restoredSelection = app;
            }
        }

        SyncFilteredApps(FilteredApps, nextItems);

        ScoopInstalledApp? nextSelection;
        if (pendingMatch is not null)
        {
            _pendingPackageSelection = null;
            nextSelection = pendingMatch;
        }
        else if (restoredSelection is not null)
        {
            nextSelection = restoredSelection;
        }
        else
        {
            nextSelection = FilteredApps.Count > 0 ? FilteredApps[0] : null;
        }

        if (!Equals(SelectedApp, nextSelection))
        {
            SelectedApp = nextSelection;
        }

        UpdateSelectedAppNotes(SelectedApp);
        UpdateSelectedAppShortcutBinding(SelectedApp);
        UpdateSelectedAppSelfUpdateState(SelectedApp);
    }

    private static void SyncFilteredApps(
        ObservableCollection<ScoopInstalledApp> target,
        List<ScoopInstalledApp> next)
    {
        if (target.Count == next.Count)
        {
            var identical = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (!Equals(target[i], next[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        var overlap = Math.Min(target.Count, next.Count);
        for (var i = 0; i < overlap; i++)
        {
            if (!Equals(target[i], next[i]))
            {
                target[i] = next[i];
            }
        }

        while (target.Count > next.Count)
        {
            target.RemoveAt(target.Count - 1);
        }

        for (var i = overlap; i < next.Count; i++)
        {
            target.Add(next[i]);
        }
    }

    private void UpdateSelectedAppShortcutBinding(ScoopInstalledApp? app)
    {
        if (app is null || _shortcutEntries.Count == 0)
        {
            SelectedAppShortcutAlias = null;
            SelectedAppShortcutAliasId = null;
            HasSelectedAppShortcut = false;
            return;
        }

        var expectedScope = app.Scope == ScoopScope.Global
            ? ShortcutScoopScope.Global
            : ShortcutScoopScope.User;
        var match = _shortcutEntries.FirstOrDefault(e =>
                        !string.IsNullOrWhiteSpace(e.ScoopAppName) &&
                        string.Equals(e.ScoopAppName, app.Name, StringComparison.OrdinalIgnoreCase) &&
                        (e.ScoopScope is null || e.ScoopScope == expectedScope))
                    ?? _shortcutEntries.FirstOrDefault(e =>
                        !string.IsNullOrWhiteSpace(e.ScoopAppName) &&
                        string.Equals(e.ScoopAppName, app.Name, StringComparison.OrdinalIgnoreCase));

        SelectedAppShortcutAlias = match?.Alias;
        SelectedAppShortcutAliasId = match?.AliasId;
        HasSelectedAppShortcut = match is not null;
    }

    private void UpdateSelectedAppNotes(ScoopInstalledApp? app)
    {
        SelectedAppNotes.Clear();
        if (app is null || app.Notes.Count == 0)
        {
            return;
        }

        var context = new ScoopNotesContext(
            app.Name,
            app.CurrentDirectory ?? app.AppDirectory,
            app.PersistDirectory,
            app.Version ?? string.Empty,
            app.Architecture ?? string.Empty);

        foreach (var expanded in NotesExtractor.Expand(app.Notes, context))
        {
            SelectedAppNotes.Add(expanded);
        }
    }

    private static bool MatchesStatusFilter(ScoopInstalledApp app, AppsInstalledStatusFilter filter) => filter switch
    {
        AppsInstalledStatusFilter.Updates => app.HasUpdate,
        AppsInstalledStatusFilter.Held => app.IsHeld,
        AppsInstalledStatusFilter.Broken => app.IsBroken,
        _ => true,
    };

    private static bool MatchesQuery(ScoopInstalledApp app, string query)
        => app.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
           (!string.IsNullOrEmpty(app.Description) && app.Description.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
           (!string.IsNullOrEmpty(app.Bucket) && app.Bucket.Contains(query, StringComparison.OrdinalIgnoreCase));
}
