using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Presents native Checkup baseline and system-health diagnostics, remediation triggers, and Scoop cleanup actions.
/// </summary>
public sealed partial class AppsMaintenancePage : Page, IRefreshablePage
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AppsMaintenancePage"/> class.
    /// </summary>
    public AppsMaintenancePage()
    {
        ViewModel = App.CurrentInstance.Services.GetRequiredService<AppsMaintenanceViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the singleton Maintenance ViewModel backing this page.
    /// </summary>
    public AppsMaintenanceViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.RunCheckupCommand.CanExecute(null)
            ? ViewModel.RunCheckupCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel.BaselineItems.Count == 0 &&
            ViewModel.SystemHealthItems.Count == 0 &&
            ViewModel.RunCheckupCommand.CanExecute(null))
        {
            _ = ViewModel.RunCheckupCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
    }

    private void OnCleanupAppsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CleanupScoopCommand.CanExecute(false))
        {
            _ = ViewModel.CleanupScoopCommand.ExecuteAsync(false);
        }
    }

    private void OnCleanupCacheClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CleanupScoopCommand.CanExecute(true))
        {
            _ = ViewModel.CleanupScoopCommand.ExecuteAsync(true);
        }
    }

    private void OnApplyFixClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CheckupItemResult item } &&
            ViewModel.ApplyRuleFixCommand.CanExecute(item))
        {
            _ = ViewModel.ApplyRuleFixCommand.ExecuteAsync(item);
        }
    }

    private void OnToggleDismissClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CheckupItemResult item } &&
            ViewModel.ToggleDismissRuleCommand.CanExecute(item))
        {
            _ = ViewModel.ToggleDismissRuleCommand.ExecuteAsync(item);
        }
    }

    private void OnAria2SplitSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: int splitCount } && ViewModel.Aria2SplitCount != splitCount)
        {
            ViewModel.Aria2SplitCount = splitCount;
        }
    }
}
