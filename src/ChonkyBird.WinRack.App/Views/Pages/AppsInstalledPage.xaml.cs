using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a <see cref="ScoopScopeFilter"/> value with its localized display label.
/// </summary>
/// <param name="Value">Filter enum value.</param>
/// <param name="Label">Localized label shown in the scope picker.</param>
public sealed record ScopeFilterOption(ScoopScopeFilter Value, string Label);

/// <summary>
/// Displays installed Scoop applications, scope/search filters, package actions, and manifest notes.
/// </summary>
public sealed partial class AppsInstalledPage : Page, ISearchablePage, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private bool _isSyncingScope;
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
        ScopeOptions =
        [
            new ScopeFilterOption(ScoopScopeFilter.All, localization.GetStringOrFallback("AppsInstalled_Scope_All", "All Scopes")),
            new ScopeFilterOption(ScoopScopeFilter.User, localization.GetStringOrFallback("AppsInstalled_Scope_User", "User")),
            new ScopeFilterOption(ScoopScopeFilter.Global, localization.GetStringOrFallback("AppsInstalled_Scope_Global", "Global")),
        ];

        InitializeComponent();
        SyncScopeSelection();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient ViewModel backing this page.
    /// </summary>
    public AppsInstalledViewModel ViewModel { get; }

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

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.FilteredApps.Count == 0 && ViewModel.RefreshCommand.CanExecute(null))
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

    private void OnScopeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingScope || ScopeComboBox.SelectedItem is not ScopeFilterOption option)
        {
            return;
        }

        ViewModel.ScopeFilter = option.Value;
    }

    private void OnRowUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.UpdateAppCommand.CanExecute(app))
        {
            _ = ViewModel.UpdateAppCommand.ExecuteAsync(app);
        }
    }
}
