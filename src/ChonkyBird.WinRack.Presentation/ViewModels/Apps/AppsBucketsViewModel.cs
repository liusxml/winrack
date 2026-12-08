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
/// ViewModel managing local Scoop buckets, Git fingerprint diagnostics, and bucket add/remove operations.
/// </summary>
public sealed partial class AppsBucketsViewModel : ObservableObject, IDisposable
{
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
        IsLoading = false;
        ErrorBanner = null;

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
    private async Task RefreshAsync(CancellationToken cancellationToken = default)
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
                forceRefreshCatalog: false,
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
    private async Task AddBucketAsync(CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildBucketAddArgs(NewBucketName, NewBucketRemoteUrl);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        var bucketDisplay = NewBucketName.Trim();
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_AddBucketTitle", $"Adding bucket {bucketDisplay}", bucketDisplay);
        var succeeded = await ExecuteBucketCommandAsync(title, args, cancellationToken).ConfigureAwait(false);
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
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        var normalized = bucketName!.Trim();
        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_AddBucketTitle", $"Adding bucket {normalized}", normalized);
        await ExecuteBucketCommandAsync(title, args, cancellationToken).ConfigureAwait(false);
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

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var argsResult = ScoopCommandBuilder.BuildBucketRemoveArgs(bucket.Name);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        var title = _errorCodeLocalizer.Localization.FormatOrFallback("Task_RemoveBucketTitle", $"Removing bucket {bucket.Name}", bucket.Name);
        await ExecuteBucketCommandAsync(title, args, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ExecuteBucketCommandAsync(
        string taskTitle,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        await _uiDispatcher.EnqueueAsync(() => ErrorBanner = null).ConfigureAwait(false);

        var outcome = await ScoopCommandTaskRunner.RunWriteAsync(
            _taskDrawer,
            _commandExecutor,
            _settingsStore,
            taskTitle,
            args,
            cancellationToken).ConfigureAwait(false);

        if (outcome.TryGetFailure(out var cmdFailure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(cmdFailure))
                .ConfigureAwait(false);
            return false;
        }

        var refreshResult = await ScoopCommandTaskRunner.RefreshWorkspaceWithSettingsAsync(
            _workspaceStore,
            _settingsStore,
            forceRefreshCatalog: true,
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
        return true;
    }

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
        Buckets.Clear();
        foreach (var bucket in snapshot.Catalog.Buckets.OrderBy(static b => b.Name, StringComparer.OrdinalIgnoreCase))
        {
            Buckets.Add(bucket);
        }

        ErrorBanner = snapshot.RootResolutionFailure is { } rootFailure
            ? _errorCodeLocalizer.FormatFailure(rootFailure)
            : null;
    }
}
