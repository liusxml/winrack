using System.ComponentModel;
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
    private readonly IServiceScope _serviceScope;
    private bool _isSyncingAria2Split;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsMaintenancePage"/> class.
    /// </summary>
    public AppsMaintenancePage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<AppsMaintenanceViewModel>();
        InitializeComponent();
        SyncAria2SplitSelection();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the scoped Maintenance ViewModel backing this page.
    /// </summary>
    public AppsMaintenanceViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.RunCheckupCommand.CanExecute(null)
            ? ViewModel.RunCheckupCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_subscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribed = true;
        }

        SyncAria2SplitSelection();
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
        if (_subscribed)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribed = false;
        }

        if (!_disposed)
        {
            _disposed = true;
            ViewModel.RunCheckupCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AppsMaintenanceViewModel.Aria2SplitCount), StringComparison.Ordinal))
        {
            SyncAria2SplitSelection();
        }
    }

    private void SyncAria2SplitSelection()
    {
        _isSyncingAria2Split = true;
        try
        {
            if (Aria2SplitCombo.SelectedItem is not int selected || selected != ViewModel.Aria2SplitCount)
            {
                Aria2SplitCombo.SelectedItem = ViewModel.Aria2SplitCount;
            }
        }
        finally
        {
            _isSyncingAria2Split = false;
        }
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
        if (_isSyncingAria2Split)
        {
            return;
        }

        if (sender is ComboBox { SelectedItem: int splitCount } && ViewModel.Aria2SplitCount != splitCount)
        {
            ViewModel.Aria2SplitCount = splitCount;
        }
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            ViewModel.StatusMessage = null;
        }
    }
}
