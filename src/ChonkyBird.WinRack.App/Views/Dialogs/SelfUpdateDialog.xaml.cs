using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Confirmation modal presented prior to launching the P2 detached single-shot GUI self-updater.
/// </summary>
public sealed partial class SelfUpdateDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SelfUpdateDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Dialog payload ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    public SelfUpdateDialog(
        SelfUpdateDialogViewModel viewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        InitializeComponent();

        Title = localization.GetStringOrFallback(
            "SelfUpdateDialog.Title",
            "Update WinRack via Scoop");
        PrimaryButtonText = localization.GetStringOrFallback(
            "SelfUpdateDialog.PrimaryButtonText",
            "Close & Update WinRack");
        CloseButtonText = localization.GetStringOrFallback("Common_Cancel", "Cancel");
    }

    /// <summary>
    /// Gets the dialog ViewModel payload.
    /// </summary>
    public SelfUpdateDialogViewModel ViewModel { get; }
}
