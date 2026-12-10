using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Read-only modal presenting the recommended Windows Terminal <c>settings.json</c> fragment for manual copy.
/// </summary>
public sealed partial class WtSettingsSnippetDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WtSettingsSnippetDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Read-only snippet ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    public WtSettingsSnippetDialog(
        WtSettingsSnippetDialogViewModel viewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        InitializeComponent();
        Title = localization.GetStringOrFallback(
            "WtSettingsSnippetDialog.Title",
            "Recommended Windows Terminal settings.json (Read-Only)");
        PrimaryButtonText = localization.GetStringOrFallback(
            "WtSettingsSnippetDialog.PrimaryButtonText",
            "Copy Snippet");
        CloseButtonText = localization.GetStringOrFallback("Common_Close", "Close");
    }

    /// <summary>
    /// Gets the backing read-only snippet ViewModel.
    /// </summary>
    public WtSettingsSnippetDialogViewModel ViewModel { get; }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ViewModel.CopySnippetCommand.Execute(null);
        args.Cancel = true;
    }
}
