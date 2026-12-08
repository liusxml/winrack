using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Top-level Apps hub page switching between Installed, Explore, Buckets, and Maintenance views.
/// </summary>
public sealed partial class AppsPage : Page, ISearchablePage, IRefreshablePage
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AppsPage"/> class.
    /// </summary>
    public AppsPage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
    }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        if (SubPageFrame.Content is ISearchablePage searchable)
        {
            searchable.FocusSearchBox();
        }
    }

    /// <inheritdoc />
    public Task RefreshAsync()
        => SubPageFrame.Content is IRefreshablePage refreshable
            ? refreshable.RefreshAsync()
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (SubPageFrame.Content is null && AppsSelectorBar.Items.Count > 0)
        {
            AppsSelectorBar.SelectedItem = AppsSelectorBar.Items[0];
        }
    }

    private void OnSelectorSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var selectedTag = sender.SelectedItem?.Tag as string;
        var destination = selectedTag switch
        {
            "Explore" => typeof(AppsExplorePage),
            "Buckets" => typeof(AppsBucketsPage),
            "Maintenance" => typeof(AppsMaintenancePage),
            _ => typeof(AppsInstalledPage),
        };

        if (SubPageFrame.CurrentSourcePageType != destination)
        {
            SubPageFrame.Navigate(destination);
        }
    }
}
