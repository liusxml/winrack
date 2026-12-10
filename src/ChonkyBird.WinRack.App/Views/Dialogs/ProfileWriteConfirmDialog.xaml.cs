using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Confirmation modal displayed before writing WinRack's fenced managed block into PowerShell <c>$PROFILE</c>.
/// </summary>
public sealed partial class ProfileWriteConfirmDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ProfileWriteConfirmDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Dialog payload ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    public ProfileWriteConfirmDialog(
        ProfileWriteConfirmDialogViewModel viewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        DetectedExternalNotice = viewModel.HasDetectedExternalComponents
            ? localization.FormatOrFallback(
                "Terminal_ProfileConfirm_ExternalDetected",
                $"Detected existing configuration outside the WinRack block ({viewModel.DetectedExternalSummary}); those components will be skipped automatically.",
                viewModel.DetectedExternalSummary)
            : string.Empty;

        InitializeComponent();
        Title = localization.GetStringOrFallback(
            "ProfileWriteConfirmDialog.Title",
            "Confirm Writing PowerShell $PROFILE Managed Block");
        PrimaryButtonText = localization.GetStringOrFallback(
            "ProfileWriteConfirmDialog.PrimaryButtonText",
            "Back Up and Write");
        CloseButtonText = localization.GetStringOrFallback("Common_Cancel", "Cancel");
    }

    /// <summary>
    /// Gets the dialog ViewModel payload.
    /// </summary>
    public ProfileWriteConfirmDialogViewModel ViewModel { get; }

    /// <summary>
    /// Gets localized notice text describing externally configured duplicate components, if any.
    /// </summary>
    public string DetectedExternalNotice { get; }
}
