using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Displays the local indexed Scoop catalog with live search, bucket filtering, and package installation.
/// </summary>
public sealed partial class AppsExplorePage : Page, ISearchablePage, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsExplorePage"/> class.
    /// </summary>
    public AppsExplorePage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<AppsExploreViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient Explore ViewModel backing this page.
    /// </summary>
    public AppsExploreViewModel ViewModel { get; }

    /// <inheritdoc />
    public void FocusSearchBox() => SearchBox.Focus(FocusState.Programmatic);

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.RefreshCatalogCommand.CanExecute(null)
            ? ViewModel.RefreshCatalogCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.SearchResults.Count == 0 && ViewModel.RefreshCatalogCommand.CanExecute(null))
        {
            _ = ViewModel.RefreshCatalogCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.RefreshCatalogCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnClearBucketFilterClick(object sender, RoutedEventArgs e)
        => ViewModel.SelectedBucketFilter = null;

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopCatalogEntry entry } &&
            ViewModel.InstallPackageCommand.CanExecute(entry))
        {
            _ = ViewModel.InstallPackageCommand.ExecuteAsync(entry);
        }
    }

    private void OnHomepageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopCatalogEntry entry } &&
            ViewModel.OpenHomepageCommand.CanExecute(entry))
        {
            ViewModel.OpenHomepageCommand.Execute(entry);
        }
    }
}
