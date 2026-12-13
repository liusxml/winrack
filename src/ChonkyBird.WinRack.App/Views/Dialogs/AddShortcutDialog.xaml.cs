using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Display option pairing a <see cref="ShortcutTargetKind"/> value with its localized selector label.
/// </summary>
/// <param name="Value">Target classification.</param>
/// <param name="Label">Localized label shown in the kind picker.</param>
public sealed record TargetKindOption(ShortcutTargetKind Value, string Label);

/// <summary>
/// Modal dialog for adding or editing a WinRack <c>Win + R</c> alias with real-time collision validation.
/// </summary>
public sealed partial class AddShortcutDialog : ContentDialog
{
    private readonly Func<AddShortcutDialogViewModel, Task<bool>>? _commitAsync;
    private readonly CancellationToken _dismissToken;
    private bool _isSyncingKind;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AddShortcutDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Validation and state ViewModel backing the form.</param>
    /// <param name="localization">Localized string provider.</param>
    /// <param name="commitAsync">Optional in-place commit callback evaluated before closing on primary button click.</param>
    /// <param name="dismissToken">Optional token signaling host-requested dismissal so shutdown confirmation is not blocked.</param>
    public AddShortcutDialog(
        AddShortcutDialogViewModel viewModel,
        ILocalizationService localization,
        Func<AddShortcutDialogViewModel, Task<bool>>? commitAsync = null,
        CancellationToken dismissToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        _commitAsync = commitAsync;
        _dismissToken = dismissToken;
        KindOptions =
        [
            new TargetKindOption(ShortcutTargetKind.Executable, localization.GetStringOrFallback("Run_Kind_Executable", "Executable")),
            new TargetKindOption(ShortcutTargetKind.Directory, localization.GetStringOrFallback("Run_Kind_Directory", "Folder")),
            new TargetKindOption(ShortcutTargetKind.Url, localization.GetStringOrFallback("Run_Kind_Url", "URL")),
        ];

        InitializeComponent();
        SyncKindSelection();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _subscribed = true;
        Closed += OnDialogClosed;
    }

    /// <summary>
    /// Gets the dialog ViewModel.
    /// </summary>
    public AddShortcutDialogViewModel ViewModel { get; }

    /// <summary>
    /// Gets localized target kind selector choices.
    /// </summary>
    public IReadOnlyList<TargetKindOption> KindOptions { get; }

    /// <summary>
    /// Gets the active commit task started by clicking the primary button, if any.
    /// </summary>
    internal Task<bool>? PendingCommitTask { get; private set; }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_commitAsync is null)
        {
            return;
        }

        var deferral = args.GetDeferral();
        var dismissedWhileRunning = false;
        try
        {
            ViewModel.SaveErrorMessage = null;
            var commitTask = _commitAsync(ViewModel);
            PendingCommitTask = commitTask;
            var (completed, saved) = await DialogService.AwaitSubmissionOrDismissAsync(
                commitTask,
                _dismissToken).ConfigureAwait(true);

            if (!completed)
            {
                dismissedWhileRunning = true;
                args.Cancel = true;
                return;
            }

            if (!saved)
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
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribed = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AddShortcutDialogViewModel.Kind), StringComparison.Ordinal))
        {
            SyncKindSelection();
        }
    }

    private void SyncKindSelection()
    {
        _isSyncingKind = true;
        try
        {
            KindComboBox.SelectedItem = KindOptions.FirstOrDefault(o => o.Value == ViewModel.Kind) ?? KindOptions[0];
        }
        finally
        {
            _isSyncingKind = false;
        }
    }

    private void OnKindSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingKind || KindComboBox.SelectedItem is not TargetKindOption option)
        {
            return;
        }

        ViewModel.Kind = option.Value;
    }

    private void OnForceShadowedOverrideClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox)
        {
            ViewModel.ForceShadowedOverride = checkBox.IsChecked == true;
        }
    }
}
