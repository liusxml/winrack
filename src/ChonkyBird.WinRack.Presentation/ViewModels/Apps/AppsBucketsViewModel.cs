using System.Collections.ObjectModel;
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
/// Describes a well-known official Scoop bucket displayed in the quick-add catalog grid.
/// </summary>
/// <param name="Name">Canonical Scoop bucket name (for example <c>extras</c> or <c>nerd-fonts</c>).</param>
/// <param name="Description">Localized summary of what packages this bucket hosts.</param>
/// <param name="IsInstalled">Whether the bucket is already added locally.</param>
public sealed record KnownBucketOption(
    string Name,
    string Description,
    bool IsInstalled);

/// <summary>
/// ViewModel managing local Scoop buckets, official known-bucket discovery, Git fingerprint diagnostics,
/// and bucket add/remove operations.
/// </summary>
public sealed partial class AppsBucketsViewModel : ObservableObject, IDisposable
{
    private static readonly (string Name, string ResourceKey, string DefaultDescription)[] KnownBucketCatalog =
    [
        ("main", "AppsBuckets_Known_Main", "Core CLI tools and foundational Scoop packages"),
        ("extras", "AppsBuckets_Known_Extras", "Popular desktop GUI apps and developer utilities"),
        ("versions", "AppsBuckets_Known_Versions", "Alternative and older versions of Scoop packages"),
        ("nerd-fonts", "AppsBuckets_Known_NerdFonts", "Patched developer monospace fonts with icon glyphs"),
        ("java", "AppsBuckets_Known_Java", "JDK distributions and JVM tooling (prefer vfox for runtimes)"),
        ("nonportable", "AppsBuckets_Known_NonPortable", "Installer-based applications requiring elevation"),
        ("games", "AppsBuckets_Known_Games", "Open-source and freeware PC games"),
        ("php", "AppsBuckets_Known_Php", "PHP builds and extensions (prefer vfox for runtimes)"),
    ];

    private readonly ScoopWorkspaceStore _workspaceStore;
    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;

    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="AppsBucketsViewModel"/>.
    /// </summary>
    /// <param name="workspaceStore">Cached Scoop workspace state provider.</param>
    /// <param name="commandExecutor">Scoop CLI executor.</param>
    /// <param name="settingsStore">Settings persistence store providing <c>customScoopRoot</c>.</param>
    /// <param name="taskDrawer">Bottom task output drawer ViewModel.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public AppsBucketsViewModel(
        ScoopWorkspaceStore workspaceStore,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(workspaceStore);
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _workspaceStore = workspaceStore;
        _commandExecutor = commandExecutor;
        _settingsStore = settingsStore;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;

        NewBucketName = string.Empty;
        NewBucketRemoteUrl = null;
        LocalBucketCount = 0;
        TotalManifestCount = 0;
        IsLoading = false;
        ErrorBanner = null;

        RebuildKnownBuckets([]);

        _workspaceStore.WorkspaceUpdated += OnWorkspaceUpdated;
        if (_workspaceStore.CurrentSnapshot is { } initialSnapshot)
        {
            ApplySnapshot(initialSnapshot);
        }
    }

    /// <summary>
    /// Gets the discovered local Scoop buckets ordered alphabetically.
    /// </summary>
    public ObservableCollection<ScoopBucketInfo> Buckets { get; } = [];

    /// <summary>
    /// Gets official Scoop known buckets with live local installation status.
    /// </summary>
    public ObservableCollection<KnownBucketOption> KnownBuckets { get; } = [];

    /// <summary>
    /// Gets or sets the bucket name typed into the Add Bucket input box.
    /// </summary>
    [ObservableProperty]
    public partial string NewBucketName { get; set; }

    /// <summary>
    /// Gets or sets the optional Git remote URL typed into the Add Bucket input box.
    /// </summary>
    [ObservableProperty]
    public partial string? NewBucketRemoteUrl { get; set; }

    /// <summary>
    /// Gets the count of locally installed buckets.
    /// </summary>
    [ObservableProperty]
    public partial int LocalBucketCount { get; set; }

    /// <summary>
    /// Gets the total number of package manifests indexed across all local buckets.
    /// </summary>
    [ObservableProperty]
    public partial int TotalManifestCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether bucket metadata is refreshing.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets an error banner message when bucket validation or command execution fails.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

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

    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken = default)
        => ScoopCommandTaskRunner.RefreshAsync(
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            forceRefreshCatalog: false,
            loading => IsLoading = loading,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken);

    [RelayCommand]
    private async Task AddBucketAsync(CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildBucketAddArgs(NewBucketName, NewBucketRemoteUrl);
        var bucketDisplay = NewBucketName.Trim();
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_AddBucketTitle", $"Adding bucket {bucketDisplay}", bucketDisplay);
        var succeeded = await ExecuteBucketCommandAsync(title, argsResult, cancellationToken).ConfigureAwait(false);
        if (succeeded)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                NewBucketName = string.Empty;
                NewBucketRemoteUrl = null;
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task AddKnownBucketAsync(string? bucketName, CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildBucketAddArgs(bucketName ?? string.Empty);
        var normalized = (bucketName ?? string.Empty).Trim();
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_AddBucketTitle", $"Adding bucket {normalized}", normalized);
        await ExecuteBucketCommandAsync(title, argsResult, cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RemoveBucketAsync(ScoopBucketInfo? bucket, CancellationToken cancellationToken = default)
    {
        if (bucket is null)
        {
            return;
        }

        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RemoveBucketConfirm_Title", "Remove Scoop bucket");
        var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Dialog_RemoveBucketConfirm_Message",
            $"Remove bucket '{bucket.Name}' from Scoop?",
            bucket.Name);
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_RemoveBucketConfirm_PrimaryAction", "Remove bucket");

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var argsResult = ScoopCommandBuilder.BuildBucketRemoveArgs(bucket.Name);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_RemoveBucketTitle", $"Removing bucket {bucket.Name}", bucket.Name);
        await ExecuteBucketCommandAsync(title, argsResult, cancellationToken).ConfigureAwait(false);
    }

    private Task<bool> ExecuteBucketCommandAsync(
        string taskTitle,
        WinRackResult<IReadOnlyList<string>> argsResult,
        CancellationToken cancellationToken)
        => ScoopCommandTaskRunner.ExecuteWriteAndRefreshAsync(
            _taskDrawer,
            _commandExecutor,
            _workspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            taskTitle,
            argsResult,
            refreshAfterSuccess: true,
            forceRefreshCatalog: true,
            () => _disposed,
            error => ErrorBanner = error,
            ApplySnapshot,
            cancellationToken);

    private void OnWorkspaceUpdated(object? sender, ScoopWorkspaceSnapshot snapshot)
        => ScoopCommandTaskRunner.DispatchSnapshotIfAlive(
            _uiDispatcher,
            () => _disposed,
            ApplySnapshot,
            snapshot);

    private void ApplySnapshot(ScoopWorkspaceSnapshot snapshot)
    {
        Buckets.Clear();
        var installedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifestTotal = 0;

        foreach (var bucket in snapshot.Catalog.Buckets.OrderBy(static b => b.Name, StringComparer.OrdinalIgnoreCase))
        {
            Buckets.Add(bucket);
            installedNames.Add(bucket.Name);
            manifestTotal += bucket.ManifestCount;
        }

        LocalBucketCount = Buckets.Count;
        TotalManifestCount = manifestTotal;
        RebuildKnownBuckets(installedNames);

        ErrorBanner = snapshot.RootResolutionFailure is { } rootFailure
            ? _errorCodeLocalizer.FormatFailure(rootFailure)
            : null;
    }

    private void RebuildKnownBuckets(HashSet<string> installedNames)
    {
        var loc = _errorCodeLocalizer.Localization;
        KnownBuckets.Clear();
        foreach (var (name, resourceKey, defaultDesc) in KnownBucketCatalog)
        {
            KnownBuckets.Add(new KnownBucketOption(
                name,
                loc.GetStringOrFallback(resourceKey, defaultDesc),
                installedNames.Contains(name)));
        }
    }
}
