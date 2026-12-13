using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a <see cref="ScoopScopeFilter"/> value with its localized display label.
/// </summary>
/// <param name="Value">Filter enum value.</param>
/// <param name="Label">Localized label shown in the scope picker.</param>
public sealed record ScopeFilterOption(ScoopScopeFilter Value, string Label);

/// <summary>
/// Displays installed Scoop applications with status/scope filter pills, Master-Detail inspector,
/// overflow lifecycle menu, Win+R shortcut linkage, and manifest notes.
/// </summary>
public sealed partial class AppsInstalledPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private bool _isSyncingScope;
    private bool _isSyncingStatus;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsInstalledPage"/> class.
    /// </summary>
    public AppsInstalledPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        ViewModel = services.GetRequiredService<AppsInstalledViewModel>();

        var localization = services.GetRequiredService<ILocalizationService>();
        MoreActionsLabel = localization.GetStringOrFallback("AppsInstalled_MoreActions_Tooltip", "More package actions");
        ScopeOptions =
        [
            new ScopeFilterOption(ScoopScopeFilter.All, localization.GetStringOrFallback("AppsInstalled_Scope_All", "All Scopes")),
            new ScopeFilterOption(ScoopScopeFilter.User, localization.GetStringOrFallback("AppsInstalled_Scope_User", "User")),
            new ScopeFilterOption(ScoopScopeFilter.Global, localization.GetStringOrFallback("AppsInstalled_Scope_Global", "Global")),
        ];

        InitializeComponent();
        SyncScopeSelection();
        SyncStatusSelection();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient ViewModel backing this page.
    /// </summary>
    public AppsInstalledViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized tooltip and accessibility label for the detail overflow menu button.
    /// </summary>
    public string MoreActionsLabel { get; }

    /// <summary>
    /// Gets the localized scope filter options shown in the scope selector.
    /// </summary>
    public IReadOnlyList<ScopeFilterOption> ScopeOptions { get; }

    /// <inheritdoc />
    public void FocusSearchBox() => SearchBox.Focus(FocusState.Programmatic);

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.RefreshCommand.CanExecute(null)
            ? ViewModel.RefreshCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AppsNavigationRequest request)
        {
            ApplyNavigationParameter(request);
        }
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is not AppsNavigationRequest request)
        {
            return;
        }

        ViewModel.ApplyNavigationRequest(request);
        SyncStatusSelection();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.RefreshCommand.CanExecute(null))
        {
            _ = ViewModel.RefreshCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.RefreshCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AppsInstalledViewModel.ScopeFilter), StringComparison.Ordinal))
        {
            SyncScopeSelection();
        }
        else if (string.Equals(e.PropertyName, nameof(AppsInstalledViewModel.StatusFilter), StringComparison.Ordinal))
        {
            SyncStatusSelection();
        }
    }

    private void SyncScopeSelection()
    {
        _isSyncingScope = true;
        try
        {
            ScopeComboBox.SelectedItem = ScopeOptions.FirstOrDefault(o => o.Value == ViewModel.ScopeFilter) ?? ScopeOptions[0];
        }
        finally
        {
            _isSyncingScope = false;
        }
    }

    private void SyncStatusSelection()
    {
        _isSyncingStatus = true;
        try
        {
            var expectedTag = ViewModel.StatusFilter.ToString();
            var match = StatusFilterBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, expectedTag, StringComparison.Ordinal));
            if (match is not null)
            {
                StatusFilterBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingStatus = false;
        }
    }

    private void OnScopeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingScope || ScopeComboBox.SelectedItem is not ScopeFilterOption option)
        {
            return;
        }

        ViewModel.ScopeFilter = option.Value;
    }

    private void OnStatusFilterSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingStatus)
        {
            return;
        }

        var tag = sender.SelectedItem?.Tag as string;
        ViewModel.StatusFilter = tag switch
        {
            "Updates" => AppsInstalledStatusFilter.Updates,
            "Held" => AppsInstalledStatusFilter.Held,
            "Broken" => AppsInstalledStatusFilter.Broken,
            _ => AppsInstalledStatusFilter.All,
        };
    }

    private void OnRowUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.UpdateAppCommand.CanExecute(app))
        {
            _ = ViewModel.UpdateAppCommand.ExecuteAsync(app);
        }
    }

    private void OnRowOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.OpenAppDirectoryCommand.CanExecute(app))
        {
            ViewModel.OpenAppDirectoryCommand.Execute(app);
        }
    }

    private void OnRowHoldClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.HoldAppCommand.CanExecute(app))
        {
            _ = ViewModel.HoldAppCommand.ExecuteAsync(app);
        }
    }

    private void OnRowUnholdClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.UnholdAppCommand.CanExecute(app))
        {
            _ = ViewModel.UnholdAppCommand.ExecuteAsync(app);
        }
    }

    private void OnRowResetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.ResetAppCommand.CanExecute(app))
        {
            _ = ViewModel.ResetAppCommand.ExecuteAsync(app);
        }
    }

    private void OnRowManageShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app })
        {
            ViewModel.SelectedApp = app;
            if (ViewModel.ManageShortcutCommand.CanExecute(null))
            {
                ViewModel.ManageShortcutCommand.Execute(null);
            }
        }
    }

    private void OnRowUninstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.UninstallAppCommand.CanExecute(app))
        {
            _ = ViewModel.UninstallAppCommand.ExecuteAsync(app);
        }
    }
}
