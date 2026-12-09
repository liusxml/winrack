using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a <see cref="RunOwnerFilter"/> value with its localized filter label.
/// </summary>
/// <param name="Value">Filter enum value.</param>
/// <param name="Label">Localized label shown in the owner selector.</param>
public sealed record RunOwnerFilterOption(RunOwnerFilter Value, string Label);

/// <summary>
/// Manages WinRack <c>Win + R</c> shortcut aliases, health diagnostics, orphan reconciliation,
/// drag-and-drop import, Desktop batch import, and Explorer <c>--add-launch</c> workflows.
/// </summary>
public sealed partial class RunPage : Page, ISearchablePage, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private readonly DialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly string _dropOverlayCaption;
    private Task? _initialLoadTask;
    private bool _isSyncingFilter;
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
        OwnerOptions =
        [
            new RunOwnerFilterOption(RunOwnerFilter.All, _localization.GetStringOrFallback("Run_Filter_All", "All Sources")),
            new RunOwnerFilterOption(RunOwnerFilter.UserCustom, _localization.GetStringOrFallback("Run_Filter_UserCustom", "User Custom")),
            new RunOwnerFilterOption(RunOwnerFilter.ScoopManaged, _localization.GetStringOrFallback("Run_Filter_ScoopManaged", "Scoop Managed")),
        ];

        InitializeComponent();
        SyncOwnerFilterSelection();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient <see cref="RunViewModel"/> backing this page.
    /// </summary>
    public RunViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized owner filter choices.
    /// </summary>
    public IReadOnlyList<RunOwnerFilterOption> OwnerOptions { get; }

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
        return await PresentAddOrEditDialogLoopAsync(dialogViewModel).ConfigureAwait(true);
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
        if (!_disposed && _initialLoadTask is null)
        {
            _initialLoadTask = ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.LoadCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void SyncOwnerFilterSelection()
    {
        _isSyncingFilter = true;
        try
        {
            OwnerFilterComboBox.SelectedItem =
                OwnerOptions.FirstOrDefault(o => o.Value == ViewModel.OwnerFilter) ?? OwnerOptions[0];
        }
        finally
        {
            _isSyncingFilter = false;
        }
    }

    private void OnOwnerFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingFilter || OwnerFilterComboBox.SelectedItem is not RunOwnerFilterOption option)
        {
            return;
        }

        ViewModel.OwnerFilter = option.Value;
    }

    private void OnAddShortcutClick(object sender, RoutedEventArgs e)
        => _ = PresentAddShortcutDialogAsync();

    private void OnImportDesktopClick(object sender, RoutedEventArgs e)
        => _ = PresentBatchAddDialogAsync(droppedPaths: null);

    private void OnRowEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item })
        {
            _ = PresentEditShortcutDialogAsync(item);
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
        _ = await PresentAddOrEditDialogLoopAsync(dialogViewModel).ConfigureAwait(true);
    }

    private async Task<bool> PresentAddOrEditDialogLoopAsync(AddShortcutDialogViewModel dialogViewModel)
    {
        while (!_disposed)
        {
            var result = await _dialogService.ShowContentDialogAsync(
                () => new AddShortcutDialog(dialogViewModel, _localization)).ConfigureAwait(true);
            if (_disposed)
            {
                return false;
            }

            if (result != ContentDialogResult.Primary)
            {
                return true;
            }

            dialogViewModel.SaveErrorMessage = null;
            var saved = await ViewModel.CommitAddOrEditAsync(dialogViewModel).ConfigureAwait(true);
            if (saved)
            {
                return true;
            }

            if (_disposed)
            {
                return false;
            }

            dialogViewModel.SaveErrorMessage ??= ViewModel.ErrorBanner;
        }

        return false;
    }

    private void OnRowDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunShortcutItem item } &&
            ViewModel.DeleteShortcutCommand.CanExecute(item))
        {
            _ = ViewModel.DeleteShortcutCommand.ExecuteAsync(item);
        }
    }

    private void OnPageDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null)
        {
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = _dropOverlayCaption;
        }
    }

    private async void OnPageDrop(object sender, DragEventArgs e)
    {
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
