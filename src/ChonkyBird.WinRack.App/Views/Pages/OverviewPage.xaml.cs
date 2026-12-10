using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Strictly offline workstation Overview dashboard displaying Scoop apps, <c>vfox</c> SDKs,
/// Win+R shortcuts, Checkup/PATH health, and unified proxy alignment.
/// </summary>
public sealed partial class OverviewPage : Page, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverviewPage"/> class.
    /// </summary>
    public OverviewPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<OverviewViewModel>();

        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the backing Overview ViewModel.
    /// </summary>
    public OverviewViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.RefreshCommand.CanExecute(null)
            ? ViewModel.RefreshCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.LoadCommand.Cancel();
            ViewModel.RefreshCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnAttentionActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OverviewAttentionItem item })
        {
            ViewModel.InvokeAttentionItemCommand.Execute(item);
        }
    }

    private void OnRuntimeChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OverviewRuntimeChip chip })
        {
            ViewModel.OpenRuntimeChipCommand.Execute(chip);
        }
    }
}
