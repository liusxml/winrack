using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// Row projection pairing a Scoop catalog entry with its live local installation state for Explore lists.
/// </summary>
/// <param name="Entry">Catalog package metadata.</param>
/// <param name="IsInstalled">Whether a package with the same name is currently installed locally.</param>
public sealed record ExploreCatalogRowItem(ScoopCatalogEntry Entry, bool IsInstalled);

/// <summary>
/// ViewModel driving the Scoop catalog explore page using the in-memory <c>WRC1</c> catalog index,
/// Master-Detail inspection, bucket filtering, advanced install flags, runtime SDK warnings, and post-install Win+R prompts.
/// </summary>
public sealed partial class AppsExploreViewModel : ObservableObject, IDisposable
{
    private const int DefaultSearchResultLimit = 100;

    private readonly ScoopWorkspaceStore _workspaceStore;
    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly INavigationService? _navigationService;
    private readonly PageFilterStateStore? _filterStateStore;
    private readonly bool _isInitializing;

    private FrozenSet<string> _installedNames = FrozenSet<string>.Empty;
    private string? _pendingPackageSelection;
    private bool _isSyncingSelection;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="AppsExploreViewModel"/>.
    /// </summary>
    /// <param name="workspaceStore">Cached Scoop workspace and catalog store.</param>
    /// <param name="commandExecutor">Scoop CLI executor.</param>
    /// <param name="settingsStore">Settings persistence store providing <c>customScoopRoot</c>.</param>
    /// <param name="taskDrawer">Bottom task output drawer ViewModel.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="shellLauncher">Shell URL launcher.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="navigationService">Optional navigation service for post-install Run binding and SDKs handoff.</param>
    /// <param name="filterStateStore">Optional session-scoped filter and selection state store.</param>
    public AppsExploreViewModel(
        ScoopWorkspaceStore workspaceStore,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        INavigationService? navigationService = null,
        PageFilterStateStore? filterStateStore = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceStore);
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _workspaceStore = workspaceStore;
        _commandExecutor = commandExecutor;
        _settingsStore = settingsStore;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _navigationService = navigationService;
        _filterStateStore = filterStateStore;

        var savedState = _filterStateStore?.GetAppsExplore();
        _isInitializing = true;
        SearchQuery = savedState?.SearchQuery ?? string.Empty;
        SelectedBucketFilter = savedState?.SelectedBucketFilter;
        _pendingPackageSelection = savedState?.SelectedPackageName;
        SelectedEntry = null;
        SelectedRow = null;
        AllowRuntimePackageOverride = false;
        InstallGlobal = false;
        InstallSkipHashCheck = false;
        InstallArchitecture = string.Empty;
        IsSelectedEntryRuntime = false;
        IsSelectedEntryInstalled = false;
        ResultCount = 0;
        LastInstalledPackageName = null;
        HasPostInstallPrompt = false;
        IsLoading = false;
        ErrorBanner = null;
        _isInitializing = false;

        _workspaceStore.WorkspaceUpdated += OnWorkspaceUpdated;
        if (_workspaceStore.CurrentSnapshot is { } initialSnapshot)
        {
            ApplySnapshot(initialSnapshot);
        }
    }

    /// <summary>
    /// Gets the observable search result entries matched from the compiled catalog.
    /// </summary>
    public ObservableCollection<ScoopCatalogEntry> SearchResults { get; } = [];

    /// <summary>
    /// Gets the enriched catalog rows pairing each entry with its local installed state.
    /// </summary>
    public ObservableCollection<ExploreCatalogRowItem> SearchResultRows { get; } = [];

    /// <summary>
    /// Gets the available bucket names discovered in the workspace for filtering.
    /// </summary>
    public ObservableCollection<string> AvailableBuckets { get; } = [];

    /// <summary>
    /// Gets or sets the package search query string.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the optional bucket filter name (<see langword="null"/> or empty for all buckets).
    /// </summary>
    [ObservableProperty]
    public partial string? SelectedBucketFilter { get; set; }

    /// <summary>
    /// Gets or sets the currently selected catalog package in the Master-Detail list.
    /// </summary>
    [ObservableProperty]
    public partial ScoopCatalogEntry? SelectedEntry { get; set; }

    /// <summary>
    /// Gets or sets the currently selected enriched catalog row in the Explore list.
    /// </summary>
    [ObservableProperty]
    public partial ExploreCatalogRowItem? SelectedRow { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether installing runtime SDK packages via Scoop
    /// skips the interactive <c>vfox</c> orthogonal boundary warning confirmation.
    /// </summary>
    [ObservableProperty]
    public partial bool AllowRuntimePackageOverride { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether advanced install passes <c>--global</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallGlobal { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether advanced install passes <c>--skip-hash-check</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallSkipHashCheck { get; set; }

    /// <summary>
    /// Gets or sets the optional explicit Scoop architecture (<c>""</c> for auto, <c>64bit</c>, <c>32bit</c>, or <c>arm64</c>).
    /// </summary>
    [ObservableProperty]
    public partial string InstallArchitecture { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedEntry"/> is a language runtime recommended for <c>vfox</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelectedEntryRuntime { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedEntry"/> is already installed locally.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelectedEntryInstalled { get; set; }

    /// <summary>
    /// Gets the number of entries currently displayed in <see cref="SearchResults"/>.
    /// </summary>
    [ObservableProperty]
    public partial int ResultCount { get; set; }

    /// <summary>
    /// Gets the name of the package most recently installed from Explore to power the post-install Win+R prompt.
    /// </summary>
    [ObservableProperty]
    public partial string? LastInstalledPackageName { get; set; }

    /// <summary>
    /// Gets a value indicating whether the post-install Win+R binding suggestion bar is visible.
    /// </summary>
    [ObservableProperty]
    public partial bool HasPostInstallPrompt { get; set; }

    /// <summary>
    /// Gets a value indicating whether a full catalog refresh is executing.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets an error banner message when Scoop scan or installation fails.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Determines whether <paramref name="packageName"/> matches a managed runtime/toolchain better handled by <c>vfox</c>.
    /// </summary>
    /// <param name="packageName">Package or <c>bucket/package</c> specifier.</param>
    /// <returns><see langword="true"/> when orthogonal runtime confirmation applies; otherwise <see langword="false"/>.</returns>
    public static bool IsManagedRuntimePackage(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return false;
        }

        var trimmed = packageName.Trim();
        var slashIndex = trimmed.LastIndexOf('/');
        var unqualified = slashIndex >= 0 ? trimmed[(slashIndex + 1)..] : trimmed;
        return RuntimePackageRegex().IsMatch(unqualified);
    }

    /// <summary>
    /// Applies a typed deep-link navigation payload (initial search query and pre-selected catalog package).
    /// </summary>
    /// <param name="request">Deep-link navigation payload.</param>
    public void ApplyNavigationRequest(AppsNavigationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!string.IsNullOrWhiteSpace(request.SelectedPackageName))
        {
            _pendingPackageSelection = request.SelectedPackageName.Trim();
            SelectedBucketFilter = null;
        }

        if (request.SearchQuery is not null)
        {
            SearchQuery = request.SearchQuery;
        }
        else if (_pendingPackageSelection is not null)
        {
            SearchQuery = string.Empty;
            ExecuteSearch();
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
            PersistFilterState();
            ExecuteSearch();
        }
    }

    partial void OnSelectedBucketFilterChanged(string? value)
    {
        if (!_isInitializing)
        {
            PersistFilterState();
            ExecuteSearch();
        }
    }

    partial void OnSelectedEntryChanged(ScoopCatalogEntry? value)
    {
        if (!_isInitializing)
        {
            PersistFilterState();
            if (!_isSyncingSelection)
            {
                _isSyncingSelection = true;
                try
                {
                    SelectedRow = value is null
                        ? null
                        : SearchResultRows.FirstOrDefault(r => ReferenceEquals(r.Entry, value) ||
                            (string.Equals(r.Entry.BucketName, value.BucketName, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(r.Entry.PackageName, value.PackageName, StringComparison.OrdinalIgnoreCase)));
                }
                finally
                {
                    _isSyncingSelection = false;
                }
            }

            UpdateSelectedEntryFlags(value);
        }
    }

    partial void OnSelectedRowChanged(ExploreCatalogRowItem? value)
    {
        if (_isInitializing || _isSyncingSelection)
        {
            return;
        }

        _isSyncingSelection = true;
        try
        {
            SelectedEntry = value?.Entry;
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    [RelayCommand]
    private Task RefreshCatalogAsync(CancellationToken cancellationToken = default)
        => ScoopCommandTaskRunner.RefreshAsync(
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            forceRefreshCatalog: true,
            loading => IsLoading = loading,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken);

    [RelayCommand]
    private async Task InstallPackageAsync(ScoopCatalogEntry? entry, CancellationToken cancellationToken = default)
    {
        var target = entry ?? SelectedEntry;
        if (target is null)
        {
            return;
        }

        var packageSpec = $"{target.BucketName}/{target.PackageName}";
        if (!AllowRuntimePackageOverride && IsManagedRuntimePackage(target.PackageName))
        {
            var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RuntimeRecommend_Title", "Runtime SDK recommended in vfox");
            var message = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_RuntimeRecommend_Message",
                $"'{packageSpec}' looks like a language runtime best managed in vfox. Install via Scoop anyway?",
                packageSpec);
            var primaryAction = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RuntimeRecommend_PrimaryAction", "Install via Scoop");

            var confirmed = await _dialogService.ShowConfirmationAsync(title, message, primaryAction, closeActionText: null, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }
        }

        var architecture = string.IsNullOrWhiteSpace(InstallArchitecture)
            ? null
            : InstallArchitecture.Trim();
        var argsResult = ScoopCommandBuilder.BuildInstallArgs(
            packageSpec,
            global: InstallGlobal,
            skipHashCheck: InstallSkipHashCheck,
            architecture: architecture);
        var taskTitle = _errorCodeLocalizer.Localization.FormatOrFallback("Task_InstallAppTitle", $"Installing {packageSpec}", packageSpec);
        var succeeded = await ScoopCommandTaskRunner.ExecuteWriteAndRefreshAsync(
            _taskDrawer,
            _commandExecutor,
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            taskTitle,
            argsResult,
            refreshAfterSuccess: true,
            forceRefreshCatalog: false,
            () => _disposed,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken).ConfigureAwait(false);

        if (succeeded && !_disposed)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    LastInstalledPackageName = target.PackageName;
                    HasPostInstallPrompt = true;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchQuery = string.Empty;
        SelectedBucketFilter = null;
    }

    [RelayCommand]
    private void OpenHomepage(ScoopCatalogEntry? entry)
        => _shellLauncher.TryOpenExternalHttpUri((entry ?? SelectedEntry)?.Homepage);

    [RelayCommand]
    private void DismissPostInstallPrompt()
    {
        HasPostInstallPrompt = false;
        LastInstalledPackageName = null;
    }

    [RelayCommand]
    private void BindLastInstalledToRun()
    {
        var pkg = LastInstalledPackageName;
        HasPostInstallPrompt = false;
        _navigationService?.NavigateTo(AppPageKey.Run, new RunNavigationRequest(SearchQuery: pkg));
    }

    [RelayCommand]
    private void OpenSdksForRuntime()
        => _navigationService?.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Workbench));

    private void OnWorkspaceUpdated(object? sender, ScoopWorkspaceSnapshot snapshot)
        => ScoopCommandTaskRunner.DispatchSnapshotIfAlive(
            _uiDispatcher,
            () => _disposed,
            ApplySnapshot,
            snapshot);

    private void ApplySnapshot(ScoopWorkspaceSnapshot snapshot)
    {
        _installedNames = snapshot.InstalledApps
            .Select(static a => a.Name)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        AvailableBuckets.Clear();
        foreach (var bucket in snapshot.Catalog.Buckets.OrderBy(static b => b.Name, StringComparer.OrdinalIgnoreCase))
        {
            AvailableBuckets.Add(bucket.Name);
        }

        ErrorBanner = snapshot.RootResolutionFailure is { } rootFailure
            ? _errorCodeLocalizer.FormatFailure(rootFailure)
            : null;

        ExecuteSearch();
    }

    private void ExecuteSearch()
    {
        var previousKey = SelectedEntry is null ? null : $"{SelectedEntry.BucketName}/{SelectedEntry.PackageName}";
        var pendingName = _pendingPackageSelection;

        SearchResults.Clear();
        SearchResultRows.Clear();
        ScoopCatalogEntry? pendingMatch = null;
        ScoopCatalogEntry? restoredSelection = null;

        var matches = _workspaceStore.SearchCatalog(SearchQuery, SelectedBucketFilter, DefaultSearchResultLimit);
        foreach (var match in matches)
        {
            SearchResults.Add(match);
            SearchResultRows.Add(new ExploreCatalogRowItem(match, _installedNames.Contains(match.PackageName)));

            if (pendingName is not null &&
                string.Equals(match.PackageName, pendingName, StringComparison.OrdinalIgnoreCase))
            {
                pendingMatch = match;
            }

            if (previousKey is not null &&
                string.Equals($"{match.BucketName}/{match.PackageName}", previousKey, StringComparison.OrdinalIgnoreCase))
            {
                restoredSelection = match;
            }
        }

        ResultCount = SearchResults.Count;

        if (pendingMatch is not null)
        {
            _pendingPackageSelection = null;
            SelectedEntry = pendingMatch;
        }
        else if (restoredSelection is not null)
        {
            SelectedEntry = restoredSelection;
        }
        else
        {
            SelectedEntry = SearchResults.Count > 0 ? SearchResults[0] : null;
        }

        UpdateSelectedEntryFlags(SelectedEntry);
    }

    private void UpdateSelectedEntryFlags(ScoopCatalogEntry? entry)
    {
        if (entry is null)
        {
            IsSelectedEntryRuntime = false;
            IsSelectedEntryInstalled = false;
            return;
        }

        IsSelectedEntryRuntime = IsManagedRuntimePackage(entry.PackageName);
        IsSelectedEntryInstalled = _installedNames.Contains(entry.PackageName);
    }

    private void PersistFilterState()
        => _filterStateStore?.SaveAppsExplore(new AppsExploreFilterState(
            SearchQuery,
            SelectedBucketFilter,
            SelectedEntry?.PackageName ?? _pendingPackageSelection));

    [GeneratedRegex(
        "^(nodejs|node|python|java|openjdk|temurin|corretto|zulu|graalvm|golang|go|rust|rustup|dotnet|dotnet-sdk|ruby|php|zig|bun|deno|gradle|maven|flutter|dart|kotlin|elixir|erlang|julia|nim|crystal)([0-9._-].*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex RuntimePackageRegex();
}
