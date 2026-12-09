using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Modal dialog reviewing and disambiguating multiple dropped or Desktop shortcut candidates before creation.
/// </summary>
public sealed partial class BatchAddShortcutDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BatchAddShortcutDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Batch validation ViewModel.</param>
    public BatchAddShortcutDialog(BatchAddShortcutViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
    }

    /// <summary>
    /// Gets the batch review ViewModel.
    /// </summary>
    public BatchAddShortcutViewModel ViewModel { get; }

    private void OnCandidateSelectedClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: BatchShortcutCandidateItem candidate } checkBox && !ViewModel.IsEmpty)
        {
            candidate.IsSelected = checkBox.IsChecked == true;
        }
    }

    private void OnCandidateShadowOverrideClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: BatchShortcutCandidateItem candidate } checkBox && !ViewModel.IsEmpty)
        {
            candidate.AllowShadowedAlias = checkBox.IsChecked == true;
        }
    }
}
