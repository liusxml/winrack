using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Modal dialog for discovering official <c>vfox</c> registry plugins or registering custom plugin repositories.
/// </summary>
public sealed partial class AddSdkPluginDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AddSdkPluginDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Backing plugins and versions ViewModel.</param>
    public AddSdkPluginDialog(SdkPluginsAndVersionsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
    }

    /// <summary>
    /// Gets the backing SDK plugins ViewModel.
    /// </summary>
    public SdkPluginsAndVersionsViewModel ViewModel { get; }

    private void OnModeSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (RegistryPanel is null || CustomPanel is null)
        {
            return;
        }

        var tag = sender.SelectedItem?.Tag as string ?? "Registry";
        RegistryPanel.Visibility = tag == "Registry" ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = tag == "Custom" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRegistryPluginAddClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxPluginInfo plugin } &&
            ViewModel.AddPluginCommand.CanExecute(plugin))
        {
            _ = ViewModel.AddPluginCommand.ExecuteAsync(plugin);
        }
    }
}
