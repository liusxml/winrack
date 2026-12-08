using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Manages local Scoop buckets including known quick-add buckets, custom Git remotes, and bucket removal.
/// </summary>
public sealed partial class AppsBucketsPage : Page, IRefreshablePage
{
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsBucketsPage"/> class.
    /// </summary>
    public AppsBucketsPage()
    {
        ViewModel = App.CurrentInstance.Services.GetRequiredService<AppsBucketsViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient Buckets ViewModel backing this page.
    /// </summary>
    public AppsBucketsViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync() => ViewModel.RefreshCommand.ExecuteAsync(null);

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.Buckets.Count == 0)
        {
            _ = ViewModel.RefreshCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.RefreshCommand.Cancel();
            ViewModel.Dispose();
        }
    }

    private void OnRemoveBucketClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopBucketInfo bucket })
        {
            _ = ViewModel.RemoveBucketCommand.ExecuteAsync(bucket);
        }
    }
}
