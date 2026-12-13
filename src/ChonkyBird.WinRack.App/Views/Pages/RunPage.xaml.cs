using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Manages WinRack <c>Win + R</c> shortcut aliases, health diagnostics, orphan reconciliation,
/// drag-and-drop import, Desktop batch import, deep-link filtering, and Explorer <c>--add-launch</c> workflows.
/// </summary>
public sealed partial class RunPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly DialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly string _dropOverlayCaption;
    private RunNavigationRequest? _pendingRequest;
    private Task? _initialLoadTask;
    private bool _isSyncingFilter;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RunPage"/> class.
    /// </summary>
    public RunPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        ViewModel = services.GetRequiredService<RunViewModel>();
        _dialogService = services.GetRequiredService<DialogService>();
        _localization = services.GetRequiredService<ILocalizationService>();

        _dropOverlayCaption = _localization.GetStringOrFallback("Run_Drop_Caption", "Add to WinRack Run");
        MoreActionsTooltip = _localization.GetStringOrFallback("Run_MoreActions_Tooltip", "More shortcut actions");

        InitializeComponent();
        SyncOwnerFilterBar();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _subscribed = true;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient <see cref="RunViewModel"/> backing this page.
    /// </summary>
    public RunViewModel ViewModel { get; }

    /// <summary>
    /// Gets localized tooltip and accessible label for the overflow menu button.
    /// </summary>
    public string MoreActionsTooltip { get; }

    /// <inheritdoc />
    public void FocusSearchBox() => SearchBox.Focus(FocusState.Programmatic);

    /// <inheritdoc />
    public Task RefreshAsync()
    {
        if (_disposed || !ViewModel.LoadCommand.CanExecute(null))
        {
            return Task.CompletedTask;
        }

        _initialLoadTask = ViewModel.LoadCommand.ExecuteAsync(null);
        return _initialLoadTask;
    }

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is RunNavigationRequest request)
        {
            _pendingRequest = request;
            if (IsLoaded)
            {
                ApplyNavigationParameter(request);
            }
        }
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is not RunNavigationRequest request || _disposed)
        {
            return;
        }

        _pendingRequest = null;
        ViewModel.ApplyNavigationRequest(request);
        SyncOwnerFilterBar();
    }

    /// <summary>
    /// Presents the Add Shortcut modal dialog, optionally pre-populated with a local target from
    /// Explorer context menu activation or single-file drag-and-drop.
    /// </summary>
    /// <param name="prefillTargetPath">Optional local file, <c>.lnk</c>, <c>.url</c>, or directory path.</param>
    /// <returns>
    /// <see langword="true"/> if the dialog workflow finished (saved or dismissed by the user);
    /// <see langword="false"/> if the page unloaded or cancelled before presentation completed.
    /// </returns>
    internal async Task<bool> PresentAddShortcutDialogAsync(string? prefillTargetPath = null)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            await EnsureLoadedAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return false;
        }

        if (_disposed)
        {
            return false;
        }

        var dialogViewModel = ViewModel.CreateAddDialogViewModel(prefillTargetPath);
        return await PresentAddOrEditDialogAsync(dialogViewModel).ConfigureAwait(true);
    }

    /// <summary>
    /// Presents the Batch Add Shortcut dialog for dropped files or Desktop shortcut discovery.
    /// </summary>
    /// <param name="droppedPaths">Dropped paths; when <see langword="null"/>, Desktop shortcuts are scanned.</param>
    /// <returns>A task that completes when the batch import workflow closes.</returns>
    internal async Task PresentBatchAddDialogAsync(IEnumerable<string>? droppedPaths = null)
    {
        if (_disposed)
        {
            return;
        }

        await EnsureLoadedAsync().ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }

        var batchViewModel = ViewModel.CreateBatchAddDialogViewModel(droppedPaths);
        var result = await _dialogService.ShowContentDialogAsync(
            () => new BatchAddShortcutDialog(batchViewModel)).ConfigureAwait(true);
        if (result == ContentDialogResult.Primary && !_disposed)
        {
            _ = await ViewModel.CommitBatchAddAsync(batchViewModel).ConfigureAwait(true);
        }
    }

    private Task EnsureLoadedAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _initialLoadTask ??= ViewModel.LoadCommand.ExecuteAsync(null);
        return _initialLoadTask;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
        }

        if (_initialLoadTask is null)
        {
            _initialLoadTask = ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (_subscribed)
        {
            _subscribed = false;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (!_disposed)
        {
            _disposed = true;
            ViewModel.LoadCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(RunViewModel.OwnerFilter), StringComparison.Ordinal))
        {
            SyncOwnerFilterBar();
        }
    }

    private void SyncOwnerFilterBar()
    {
        if (OwnerFilterBar is null)
        {
            return;
        }

        _isSyncingFilter = true;
        try
        {
            var tag = ViewModel.OwnerFilter.ToString();
            var match = OwnerFilterBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
            if (match is not null)
            {
                OwnerFilterBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingFilter = false;
        }
    }

    private void OnOwnerFilterBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingFilter || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        if (Enum.TryParse<RunOwnerFilter>(tag, out var parsed) && ViewModel.OwnerFilter != parsed)
        {
            ViewModel.OwnerFilter = parsed;
        }
    }

    private void OnAddShortcutClick(object sender, RoutedEventArgs e)
        => _ = PresentAddShortcutDialogAsync();

    private void OnImportDesktopClick(object sender, RoutedEventArgs e)
        => _ = PresentBatchAddDialogAsync(droppedPaths: null);

    private void OnRowLaunchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item } &&
            ViewModel.LaunchShortcutCommand.CanExecute(item))
        {
            _ = ViewModel.LaunchShortcutCommand.ExecuteAsync(item);
        }
    }

    private void OnRowEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item })
        {
            _ = PresentEditShortcutDialogAsync(item);
        }
    }

    private void OnRowOpenTargetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item } &&
            ViewModel.OpenTargetLocationCommand.CanExecute(item))
        {
            ViewModel.OpenTargetLocationCommand.Execute(item);
        }
    }

    private void OnRowCopyCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item } &&
            ViewModel.CopyCliLaunchCommand.CanExecute(item))
        {
            ViewModel.CopyCliLaunchCommand.Execute(item);
        }
    }

    private void OnRowDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item } &&
            ViewModel.DeleteShortcutCommand.CanExecute(item))
        {
            _ = ViewModel.DeleteShortcutCommand.ExecuteAsync(item);
        }
    }

    private void OnSelectedEditClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedShortcut is { } selected)
        {
            _ = PresentEditShortcutDialogAsync(selected);
        }
    }

    private async Task PresentEditShortcutDialogAsync(RunShortcutItem item)
    {
        if (_disposed)
        {
            return;
        }

        var dialogViewModel = ViewModel.CreateEditDialogViewModel(item);
        _ = await PresentAddOrEditDialogAsync(dialogViewModel).ConfigureAwait(true);
    }

    private async Task<bool> PresentAddOrEditDialogAsync(AddShortcutDialogViewModel dialogViewModel)
    {
        if (_disposed)
        {
            return false;
        }

        AddShortcutDialog? activeDialog = null;
        _ = await _dialogService.ShowContentDialogAsync(dismissToken =>
        {
            activeDialog = new AddShortcutDialog(
                dialogViewModel,
                _localization,
                async vm =>
                {
                    if (_disposed)
                    {
                        return true;
                    }

                    var saved = await ViewModel.CommitAddOrEditAsync(vm).ConfigureAwait(true);
                    if (!saved && !_disposed)
                    {
                        vm.SaveErrorMessage ??= ViewModel.ErrorBanner;
                    }

                    return saved;
                },
                dismissToken);
            return activeDialog;
        }).ConfigureAwait(true);

        if (activeDialog?.PendingCommitTask is { IsCompleted: false } pendingCommit)
        {
            _ = await pendingCommit.ConfigureAwait(true);
        }

        return !_disposed;
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            ViewModel.StatusMessage = null;
        }
    }

    private void OnPageDragEnter(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            DragOverlayBorder.Visibility = Visibility.Visible;
        }
    }

    private void OnPageDragLeave(object sender, DragEventArgs e)
        => DragOverlayBorder.Visibility = Visibility.Collapsed;

    private void OnPageDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        DragOverlayBorder.Visibility = Visibility.Visible;
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null)
        {
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = _dropOverlayCaption;
        }
    }

    private async void OnPageDrop(object sender, DragEventArgs e)
    {
        DragOverlayBorder.Visibility = Visibility.Collapsed;
        if (_disposed || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync().AsTask().ConfigureAwait(true);
            var paths = items
                .Select(static item => item.Path)
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (paths.Length == 1)
            {
                await PresentAddShortcutDialogAsync(paths[0]).ConfigureAwait(true);
            }
            else if (paths.Length > 1)
            {
                await PresentBatchAddDialogAsync(paths).ConfigureAwait(true);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }
}
