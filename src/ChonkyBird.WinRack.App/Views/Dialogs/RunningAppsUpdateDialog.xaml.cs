using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Interactive P1 modal coordinating user-approved graceful close, optional secondary-confirmed
/// force termination, Scoop update, and fresh-environment relaunch for running Scoop applications.
/// </summary>
public sealed partial class RunningAppsUpdateDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RunningAppsUpdateDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Dialog coordination ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    public RunningAppsUpdateDialog(
        RunningAppsUpdateDialogViewModel viewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        InitializeComponent();

        Title = localization.GetStringOrFallback(
            "RunningAppsUpdateDialog.Title",
            "Running Applications Detected");
        CloseButtonText = localization.GetStringOrFallback(
            "RunningAppsUpdateDialog.CloseButtonText",
            "Done");
        Closing += OnDialogClosing;
        Closed += OnDialogClosed;
    }

    /// <summary>
    /// Gets the dialog coordination ViewModel.
    /// </summary>
    public RunningAppsUpdateDialogViewModel ViewModel { get; }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (ViewModel.IsBusy)
        {
            args.Cancel = true;
        }
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        Closing -= OnDialogClosing;
        Closed -= OnDialogClosed;
    }

    private void OnGracefulCloseAndUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OccupiedAppUpdateItemViewModel item } &&
            ViewModel.GracefulCloseAndUpdateCommand.CanExecute(item))
        {
            _ = ViewModel.GracefulCloseAndUpdateCommand.ExecuteAsync(item);
        }
    }

    private void OnForceTerminateAndUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OccupiedAppUpdateItemViewModel item } &&
            ViewModel.ForceTerminateAndUpdateCommand.CanExecute(item))
        {
            _ = ViewModel.ForceTerminateAndUpdateCommand.ExecuteAsync(item);
        }
    }

    private void OnSkipItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OccupiedAppUpdateItemViewModel item } &&
            ViewModel.SkipItemCommand.CanExecute(item))
        {
            ViewModel.SkipItemCommand.Execute(item);
        }
    }
}
