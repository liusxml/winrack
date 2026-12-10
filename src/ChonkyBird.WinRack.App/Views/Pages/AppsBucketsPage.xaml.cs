using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Manages local Scoop buckets including official known-bucket cards, custom Git remotes, and bucket removal.
/// </summary>
public sealed partial class AppsBucketsPage : Page, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsBucketsPage"/> class.
    /// </summary>
    public AppsBucketsPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<AppsBucketsViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient Buckets ViewModel backing this page.
    /// </summary>
    public AppsBucketsViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.RefreshCommand.CanExecute(null)
            ? ViewModel.RefreshCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.Buckets.Count == 0 && ViewModel.RefreshCommand.CanExecute(null))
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
            _serviceScope.Dispose();
        }
    }

    private void OnAddKnownBucketClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string bucketName } &&
            ViewModel.AddKnownBucketCommand.CanExecute(bucketName))
        {
            _ = ViewModel.AddKnownBucketCommand.ExecuteAsync(bucketName);
        }
    }

    private void OnRemoveBucketClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopBucketInfo bucket } &&
            ViewModel.RemoveBucketCommand.CanExecute(bucket))
        {
            _ = ViewModel.RemoveBucketCommand.ExecuteAsync(bucket);
        }
    }
}
