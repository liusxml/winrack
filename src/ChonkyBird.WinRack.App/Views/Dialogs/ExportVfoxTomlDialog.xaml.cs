using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Pairs a <see cref="VfoxTomlWriteMode"/> value with its localized display label.
/// </summary>
/// <param name="Mode">Write mode value.</param>
/// <param name="Label">Localized display text.</param>
public sealed record TomlWriteModeOption(VfoxTomlWriteMode Mode, string Label);

/// <summary>
/// Modal dialog for selecting installed SDK versions/aliases and exporting a project-local <c>.vfox.toml</c>.
/// </summary>
public sealed partial class ExportVfoxTomlDialog : ContentDialog
{
    private readonly CancellationToken _dismissToken;
    private bool _isSyncingWriteMode;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExportVfoxTomlDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Dialog state ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    /// <param name="dismissToken">Optional token signaling host-requested dismissal so shutdown confirmation is not blocked.</param>
    public ExportVfoxTomlDialog(
        ExportVfoxTomlViewModel viewModel,
        ILocalizationService localization,
        CancellationToken dismissToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        _dismissToken = dismissToken;
        WriteModeLabel = localization.GetStringOrFallback("Sdks_Export_WriteMode_Label", "Write mode");
        WriteModeOptions =
        [
            new TomlWriteModeOption(
                VfoxTomlWriteMode.IncrementalMerge,
                localization.GetStringOrFallback("Sdks_Export_Mode_IncrementalMerge", "Incremental merge (preserve comments and other sections)")),
            new TomlWriteModeOption(
                VfoxTomlWriteMode.FullOverwrite,
                localization.GetStringOrFallback("Sdks_Export_Mode_FullOverwrite", "Full overwrite")),
        ];

        InitializeComponent();
        SyncWriteModeSelection();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _subscribed = true;
        Closed += OnDialogClosed;
    }

    /// <summary>
    /// Gets the backing export dialog ViewModel.
    /// </summary>
    public ExportVfoxTomlViewModel ViewModel { get; }

    /// <summary>
    /// Gets localized accessible label for the write mode combo box.
    /// </summary>
    public string WriteModeLabel { get; }

    /// <summary>
    /// Gets localized write mode choices.
    /// </summary>
    public IReadOnlyList<TomlWriteModeOption> WriteModeOptions { get; }

    /// <summary>
    /// Gets the active export task started by clicking the primary button, if any.
    /// </summary>
    internal Task<bool>? PendingExportTask { get; private set; }

    /// <summary>
    /// Presents the export dialog behind <paramref name="dialogService"/>, awaits any in-flight export if the
    /// dialog yields to a window-close confirmation, and disposes <paramref name="dialogViewModel"/> on completion.
    /// </summary>
    /// <param name="dialogService">Host dialog service providing serialized presentation and dismissal coordination.</param>
    /// <param name="dialogViewModel">Scoped export dialog ViewModel (disposed before returning).</param>
    /// <param name="localization">Host localization service.</param>
    /// <returns>The persisted generation result when export succeeded; otherwise <see langword="null"/>.</returns>
    internal static async Task<VfoxTomlGenerationResult?> ShowAndExportAsync(
        DialogService dialogService,
        ExportVfoxTomlViewModel dialogViewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(dialogViewModel);
        ArgumentNullException.ThrowIfNull(localization);

        try
        {
            ExportVfoxTomlDialog? activeDialog = null;
            var result = await dialogService.ShowContentDialogAsync(dismissToken =>
            {
                activeDialog = new ExportVfoxTomlDialog(dialogViewModel, localization, dismissToken);
                return activeDialog;
            }).ConfigureAwait(true);

            var succeeded = result == ContentDialogResult.Primary;
            if (!succeeded && activeDialog?.PendingExportTask is { } pendingExport)
            {
                succeeded = await pendingExport.ConfigureAwait(true);
            }

            return succeeded ? dialogViewModel.LastResult : null;
        }
        finally
        {
            dialogViewModel.Dispose();
        }
    }

    private void SyncWriteModeSelection()
    {
        _isSyncingWriteMode = true;
        try
        {
            WriteModeComboBox.SelectedItem =
                WriteModeOptions.FirstOrDefault(o => o.Mode == ViewModel.WriteMode) ?? WriteModeOptions[0];
        }
        finally
        {
            _isSyncingWriteMode = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExportVfoxTomlViewModel.WriteMode))
        {
            SyncWriteModeSelection();
        }
    }

    private void OnWriteModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingWriteMode || WriteModeComboBox.SelectedItem is not TomlWriteModeOption option)
        {
            return;
        }

        ViewModel.WriteMode = option.Mode;
    }

    private void OnSdkSelectionCheckClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasExportableSdks && sender is CheckBox { Tag: ExportSdkSelectionItem item } checkBox)
        {
            item.IsSelected = checkBox.IsChecked == true;
        }
    }

    private void OnRowVersionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.HasExportableSdks &&
            sender is ComboBox { Tag: ExportSdkSelectionItem item, SelectedItem: string selected } &&
            !string.Equals(item.SelectedVersionOrAlias, selected, StringComparison.Ordinal))
        {
            item.SelectedVersionOrAlias = selected;
        }
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        var dismissedWhileRunning = false;
        try
        {
            // Explicitly opt out of _dismissToken: yielding the modal for a window-close prompt
            // must not cancel the tracked write before the user confirms shutdown.
            var exportTask = ViewModel.ExportAsync(CancellationToken.None);
            PendingExportTask = exportTask;
            var (completed, succeeded) = await DialogService.AwaitSubmissionOrDismissAsync(
                exportTask,
                _dismissToken).ConfigureAwait(true);

            if (!completed)
            {
                dismissedWhileRunning = true;
                args.Cancel = true;
                return;
            }

            if (!succeeded)
            {
                args.Cancel = true;
            }
        }
        finally
        {
            deferral.Complete();
            if (dismissedWhileRunning)
            {
                Hide();
            }
        }
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        Closed -= OnDialogClosed;
        if (_subscribed)
        {
            _subscribed = false;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }
}
