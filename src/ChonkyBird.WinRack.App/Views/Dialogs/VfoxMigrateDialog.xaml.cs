using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Decision modal displayed when changing <c>vfox</c> <c>storage.sdkPath</c>, allowing the user to choose
/// between native <c>vfox migrate</c> and updating <c>config.yaml</c> only.
/// </summary>
public sealed partial class VfoxMigrateDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VfoxMigrateDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Dialog payload ViewModel.</param>
    /// <param name="localization">Host localization service.</param>
    public VfoxMigrateDialog(
        VfoxMigrateDialogViewModel viewModel,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localization);

        ViewModel = viewModel;
        IntroText = localization.FormatOrFallback(
            "VfoxMigrateDialog_IntroFormat",
            $"Detected {viewModel.InstalledSdksCount} installed SDK plugin(s). Choose how to apply the new storage.sdkPath (WinRack acquires LockDomain.Vfox and records a rollback snapshot):",
            viewModel.InstalledSdksCount);
        CurrentPathLine = localization.FormatOrFallback(
            "VfoxMigrateDialog_CurrentPathFormat",
            $"Current path: {viewModel.CurrentStoragePath}",
            viewModel.CurrentStoragePath);
        TargetPathLine = localization.FormatOrFallback(
            "VfoxMigrateDialog_TargetPathFormat",
            $"New path: {viewModel.TargetStoragePath}",
            viewModel.TargetStoragePath);

        InitializeComponent();
        Title = localization.GetStringOrFallback(
            "VfoxMigrateDialog.Title",
            "Change vfox SDK Storage Directory (storage.sdkPath)");
        PrimaryButtonText = localization.GetStringOrFallback(
            "VfoxMigrateDialog.PrimaryButtonText",
            "Run vfox migrate");
        SecondaryButtonText = localization.GetStringOrFallback(
            "VfoxMigrateDialog.SecondaryButtonText",
            "Update config.yaml Only");
        CloseButtonText = localization.GetStringOrFallback("Common_Cancel", "Cancel");
    }

    /// <summary>
    /// Gets the dialog ViewModel payload.
    /// </summary>
    public VfoxMigrateDialogViewModel ViewModel { get; }

    /// <summary>
    /// Gets the formatted introductory explanation text.
    /// </summary>
    public string IntroText { get; }

    /// <summary>
    /// Gets the formatted current storage path line.
    /// </summary>
    public string CurrentPathLine { get; }

    /// <summary>
    /// Gets the formatted target storage path line.
    /// </summary>
    public string TargetPathLine { get; }
}
