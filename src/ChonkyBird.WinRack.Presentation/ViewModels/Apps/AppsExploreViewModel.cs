using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;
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
/// ViewModel driving the Scoop catalog explore page using the in-memory <c>WRC1</c> catalog index,
/// bucket filtering, runtime SDK warnings, and supervised package installation.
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
    private readonly bool _isInitializing;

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
    public AppsExploreViewModel(
        ScoopWorkspaceStore workspaceStore,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher)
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

        _isInitializing = true;
        SearchQuery = string.Empty;
        SelectedBucketFilter = null;
        AllowRuntimePackageOverride = false;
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
    /// Gets or sets a value indicating whether installing runtime SDK packages via Scoop
    /// skips the interactive <c>vfox</c> orthogonal boundary warning confirmation.
    /// </summary>
    [ObservableProperty]
    public partial bool AllowRuntimePackageOverride { get; set; }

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
            ExecuteSearch();
        }
    }

    partial void OnSelectedBucketFilterChanged(string? value)
    {
        if (!_isInitializing)
        {
            ExecuteSearch();
        }
    }

    [RelayCommand]
    private async Task RefreshCatalogAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsLoading = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            var refreshResult = await ScoopCommandTaskRunner.RefreshWorkspaceWithSettingsAsync(
                _workspaceStore,
                _settingsStore,
                forceRefreshCatalog: true,
                cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (refreshResult.TryGetSuccess(out var snapshot))
                {
                    ApplySnapshot(snapshot);
                }
                else if (refreshResult.TryGetFailure(out var failure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly by user navigation or close.
        }
        finally
        {
            await _uiDispatcher.EnqueueAsync(() => IsLoading = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task InstallPackageAsync(ScoopCatalogEntry? entry, CancellationToken cancellationToken = default)
    {
        if (entry is null)
        {
            return;
        }

        var packageSpec = $"{entry.BucketName}/{entry.PackageName}";
        if (!AllowRuntimePackageOverride && IsManagedRuntimePackage(entry.PackageName))
        {
            var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RuntimeRecommend_Title", "Runtime SDK recommended in vfox");
            var message = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_RuntimeRecommend_Message",
                $"'{packageSpec}' looks like a language runtime best managed in vfox. Install via Scoop anyway?",
                packageSpec);

            var confirmed = await _dialogService.ShowConfirmationAsync(title, message, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }
        }

        var argsResult = ScoopCommandBuilder.BuildInstallArgs(packageSpec);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        await _uiDispatcher.EnqueueAsync(() => ErrorBanner = null).ConfigureAwait(false);

        var taskTitle = _errorCodeLocalizer.Localization.FormatOrFallback("Task_InstallAppTitle", $"Installing {packageSpec}", packageSpec);
        var outcome = await ScoopCommandTaskRunner.RunWriteAsync(
            _taskDrawer,
            _commandExecutor,
            _settingsStore,
            taskTitle,
            args,
            cancellationToken).ConfigureAwait(false);

        if (outcome.TryGetFailure(out var installFailure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(installFailure))
                .ConfigureAwait(false);
            return;
        }

        var refreshResult = await ScoopCommandTaskRunner.RefreshWorkspaceWithSettingsAsync(
            _workspaceStore,
            _settingsStore,
            forceRefreshCatalog: false,
            cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (refreshResult.TryGetSuccess(out var refreshed))
            {
                ApplySnapshot(refreshed);
            }
            else if (refreshResult.TryGetFailure(out var refreshFailure))
            {
                ErrorBanner = _errorCodeLocalizer.FormatFailure(refreshFailure);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenHomepage(ScoopCatalogEntry? entry)
        => _shellLauncher.TryOpenExternalHttpUri(entry?.Homepage);

    private void OnWorkspaceUpdated(object? sender, ScoopWorkspaceSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        _ = _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                ApplySnapshot(snapshot);
            }
        });
    }

    private void ApplySnapshot(ScoopWorkspaceSnapshot snapshot)
    {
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
        SearchResults.Clear();
        var bucketFilter = string.IsNullOrWhiteSpace(SelectedBucketFilter)
            ? null
            : SelectedBucketFilter.Trim();

        foreach (var entry in _workspaceStore.SearchCatalog(SearchQuery, bucketFilter, DefaultSearchResultLimit))
        {
            SearchResults.Add(entry);
        }
    }

    [GeneratedRegex(@"^(java|openjdk|temurin|zulu|corretto|graalvm|nodejs|node|python|go|golang|flutter|maven|gradle|dotnet)([-0-9].*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RuntimePackageRegex();
}
