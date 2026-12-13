using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Pairs a <see cref="VfoxPathMode"/> value with its localized selector label.
/// </summary>
/// <param name="Value">PATH mode value.</param>
/// <param name="Label">Localized display label.</param>
public sealed record PathModeOption(VfoxPathMode Value, string Label);

/// <summary>
/// Pairs a <see cref="VfoxLegacyVersionStrategy"/> value with its localized selector label.
/// </summary>
/// <param name="Value">Legacy version resolution strategy value.</param>
/// <param name="Label">Localized display label.</param>
public sealed record LegacyStrategyOption(VfoxLegacyVersionStrategy Value, string Label);

/// <summary>
/// Pairs a <c>cache.availableHookDuration</c> preset token with its localized selector label.
/// </summary>
/// <param name="value">Raw <c>vfox</c> duration token (for example <c>12h</c>, <c>24h</c>, <c>-1</c>, or <c>0</c>).</param>
/// <param name="label">Localized display label.</param>
public sealed class CacheDurationOption(string value, string label)
{
    /// <summary>
    /// Gets the raw <c>vfox</c> duration token.
    /// </summary>
    public string Value { get; } = value;

    /// <summary>
    /// Gets the localized display label.
    /// </summary>
    public string Label { get; } = label;

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>
/// Thin top-level <c>vfox</c> SDK management shell that owns the shared <see cref="IServiceScope"/>,
/// coordinates cross-tab inventory refreshes, and defers the Diagnostics and Settings tabs via <c>x:Load</c>.
/// </summary>
public sealed partial class SdksPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly DialogService _dialogService;
    private readonly ILocalizationService _localization;
    private SdksNavigationRequest? _pendingRequest;
    private bool _overviewLoaded;
    private bool _pluginsLoaded;
    private bool _settingsLoaded;
    private bool _overviewSubscribed;
    private bool _pluginsSubscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdksPage"/> class.
    /// </summary>
    public SdksPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        OverviewViewModel = services.GetRequiredService<SdksOverviewViewModel>();
        PluginsViewModel = services.GetRequiredService<SdkPluginsAndVersionsViewModel>();
        SettingsViewModel = services.GetRequiredService<VfoxSettingsViewModel>();
        _dialogService = services.GetRequiredService<DialogService>();
        _localization = services.GetRequiredService<ILocalizationService>();

        InitializeComponent();
        OverviewViewModel.InventoryChanged += OnOverviewInventoryChanged;
        _overviewSubscribed = true;
        PluginsViewModel.InventoryChanged += OnPluginsInventoryChanged;
        _pluginsSubscribed = true;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the Overview, global switch, <c>vfox doctor</c>, and <c>PATH</c> conflict ViewModel.
    /// </summary>
    public SdksOverviewViewModel OverviewViewModel { get; }

    /// <summary>
    /// Gets the Plugins, Versions, Aliases, and External Link Discovery ViewModel.
    /// </summary>
    public SdkPluginsAndVersionsViewModel PluginsViewModel { get; }

    /// <summary>
    /// Gets the <c>config.yaml</c> settings and shell hook guidance ViewModel.
    /// </summary>
    public VfoxSettingsViewModel SettingsViewModel { get; }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        if (WorkbenchView.Visibility == Visibility.Visible)
        {
            WorkbenchView.FocusSearchBox();
        }
    }

    /// <inheritdoc />
    public async Task RefreshAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (SettingsView?.Visibility == Visibility.Visible && SettingsViewModel.LoadCommand.CanExecute(null))
        {
            await SettingsViewModel.LoadCommand.ExecuteAsync(null).ConfigureAwait(true);
            return;
        }

        if (DiagnosticsView?.Visibility == Visibility.Visible && OverviewViewModel.RunDoctorCommand.CanExecute(null))
        {
            await OverviewViewModel.RunDoctorCommand.ExecuteAsync(null).ConfigureAwait(true);
            return;
        }

        if (OverviewViewModel.LoadCommand.CanExecute(null))
        {
            await OverviewViewModel.LoadCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        if (!_disposed && PluginsViewModel.LoadCommand.CanExecute(null))
        {
            await PluginsViewModel.LoadCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
    }

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is SdksNavigationRequest request)
        {
            _pendingRequest = request;
            if (IsLoaded)
            {
                ApplyNavigationParameter(request);
            }
        }
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is not SdksNavigationRequest request)
        {
            return;
        }

        _pendingRequest = request;
        var targetTag = request.Tab switch
        {
            SdksSubTab.Diagnostics => "Diagnostics",
            SdksSubTab.Settings => "Settings",
            _ => "Workbench",
        };

        if (!string.IsNullOrWhiteSpace(request.SelectedSdkName))
        {
            PluginsViewModel.SelectSdkByName(request.SelectedSdkName);
            OverviewViewModel.SelectSdkByName(request.SelectedSdkName);
        }

        var match = SdksSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal));
        if (match is not null)
        {
            SdksSelectorBar.SelectedItem = match;
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_overviewLoaded && OverviewViewModel.LoadCommand.CanExecute(null))
        {
            _overviewLoaded = true;
            _ = OverviewViewModel.LoadCommand.ExecuteAsync(null);
        }

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
            _pendingRequest = null;
            EnsureWorkbenchLoaded();
            return;
        }

        if (SdksSelectorBar.SelectedItem is null && SdksSelectorBar.Items.Count > 0)
        {
            SdksSelectorBar.SelectedItem = SdksSelectorBar.Items[0];
        }

        EnsureWorkbenchLoaded();
    }

    private void EnsureWorkbenchLoaded()
    {
        if (!_pluginsLoaded && PluginsViewModel.LoadCommand.CanExecute(null))
        {
            _pluginsLoaded = true;
            _ = PluginsViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (_overviewSubscribed)
        {
            _overviewSubscribed = false;
            OverviewViewModel.InventoryChanged -= OnOverviewInventoryChanged;
        }

        if (_pluginsSubscribed)
        {
            _pluginsSubscribed = false;
            PluginsViewModel.InventoryChanged -= OnPluginsInventoryChanged;
        }

        if (!_disposed)
        {
            _disposed = true;
            OverviewViewModel.LoadCommand.Cancel();
            OverviewViewModel.RunDoctorCommand.Cancel();
            PluginsViewModel.LoadCommand.Cancel();
            PluginsViewModel.FetchAvailablePluginsCommand.Cancel();
            PluginsViewModel.SearchVersionsCommand.Cancel();
            PluginsViewModel.DetectExternalSdksCommand.Cancel();
            SettingsViewModel.LoadCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnSectionSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var selectedTag = sender.SelectedItem?.Tag as string ?? "Workbench";
        if (selectedTag == "Diagnostics")
        {
            _ = FindName(nameof(DiagnosticsView));
        }
        else if (selectedTag == "Settings")
        {
            _ = FindName(nameof(SettingsView));
        }

        WorkbenchView.Visibility = selectedTag == "Workbench" ? Visibility.Visible : Visibility.Collapsed;
        if (DiagnosticsView is not null)
        {
            DiagnosticsView.Visibility = selectedTag == "Diagnostics" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (SettingsView is not null)
        {
            SettingsView.Visibility = selectedTag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_disposed)
        {
            return;
        }

        if (selectedTag == "Workbench")
        {
            EnsureWorkbenchLoaded();
        }
        else if (selectedTag == "Diagnostics" && !OverviewViewModel.HasDoctorReport && OverviewViewModel.RunDoctorCommand.CanExecute(null))
        {
            _ = OverviewViewModel.RunDoctorCommand.ExecuteAsync(null);
        }
        else if (selectedTag == "Settings")
        {
            if (!_settingsLoaded && SettingsViewModel.LoadCommand.CanExecute(null))
            {
                _settingsLoaded = true;
                _ = SettingsViewModel.LoadCommand.ExecuteAsync(null);
            }
            else if (_settingsLoaded)
            {
                SettingsViewModel.RefreshEffectiveStorageSdkFolderAvailability();
            }
        }
    }

    private void OnPluginsInventoryChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (OverviewViewModel.LoadCommand.CanExecute(null))
        {
            _ = OverviewViewModel.LoadCommand.ExecuteAsync(null);
        }

        if (_settingsLoaded)
        {
            SettingsViewModel.RefreshEffectiveStorageSdkFolderAvailability();
        }
    }

    private void OnOverviewInventoryChanged(object? sender, EventArgs e)
    {
        if (!_disposed && PluginsViewModel.LoadCommand.CanExecute(null))
        {
            _ = PluginsViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnWorkbenchRefreshRequested(object? sender, EventArgs e)
        => _ = RefreshAsync();

    private void OnAddPluginRequested(object? sender, EventArgs e)
        => _ = PresentAddPluginDialogAsync();

    private void OnExportTomlRequested(object? sender, EventArgs e)
        => _ = PresentExportTomlDialogAsync();

    private async Task PresentAddPluginDialogAsync()
    {
        if (_disposed)
        {
            return;
        }

        _ = await _dialogService.ShowContentDialogAsync(
            () => new AddSdkPluginDialog(PluginsViewModel)).ConfigureAwait(true);
    }

    private async Task PresentExportTomlDialogAsync()
    {
        if (_disposed)
        {
            return;
        }

        var dialogViewModel = OverviewViewModel.CreateExportDialogViewModel();
        if (await ExportVfoxTomlDialog.ShowAndExportAsync(_dialogService, dialogViewModel, _localization)
                .ConfigureAwait(true) is { } generated
            && !_disposed)
        {
            OverviewViewModel.ReportExportSuccess(generated);
        }
    }
}
