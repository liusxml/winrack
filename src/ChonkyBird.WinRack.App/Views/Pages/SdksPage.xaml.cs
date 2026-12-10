using System.ComponentModel;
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
/// Top-level <c>vfox</c> SDK management hub covering global overview and <c>.vfox.toml</c> export,
/// plugin and version management with external SDK discovery, and comment-preserving configuration/shell guidance.
/// </summary>
public sealed partial class SdksPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly DialogService _dialogService;
    private readonly ILocalizationService _localization;
    private SdksNavigationRequest? _pendingRequest;
    private bool _overviewLoaded;
    private bool _overviewDirty;
    private bool _pluginsLoaded;
    private bool _settingsLoaded;
    private bool _isSyncingCombos;
    private bool _overviewSubscribed;
    private bool _settingsSubscribed;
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

        AvailableVersionLabel = _localization.GetStringOrFallback("Sdks_Plugins_AvailableVersionLabel", "Available version");
        PathModeLabel = _localization.GetStringOrFallback("Sdks_Settings_PathModeLabel", "PATH mode");
        LegacyStrategyLabel = _localization.GetStringOrFallback("Sdks_Settings_LegacyStrategyLabel", "Legacy strategy");

        PathModeOptions =
        [
            new PathModeOption(VfoxPathMode.Baseline, _localization.GetStringOrFallback("Sdks_Settings_PathMode_Baseline", "Baseline (recommended)")),
            new PathModeOption(VfoxPathMode.Legacy, _localization.GetStringOrFallback("Sdks_Settings_PathMode_Legacy", "Legacy")),
            new PathModeOption(VfoxPathMode.Aggressive, _localization.GetStringOrFallback("Sdks_Settings_PathMode_Aggressive", "Aggressive")),
        ];

        LegacyStrategyOptions =
        [
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.LatestInstalled, _localization.GetStringOrFallback("Sdks_Settings_Legacy_LatestInstalled", "Latest installed")),
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.LatestAvailable, _localization.GetStringOrFallback("Sdks_Settings_Legacy_LatestAvailable", "Latest available")),
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.Specified, _localization.GetStringOrFallback("Sdks_Settings_Legacy_Specified", "Exact specified")),
        ];

        InitializeComponent();
        SyncSettingsCombos();
        OverviewViewModel.PropertyChanged += OnOverviewViewModelPropertyChanged;
        _overviewSubscribed = true;
        SettingsViewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
        _settingsSubscribed = true;
        PluginsViewModel.InventoryChanged += OnPluginsInventoryChanged;
        _pluginsSubscribed = true;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the Overview and <c>vfox doctor</c> ViewModel.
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

    /// <summary>
    /// Gets accessible label for the remote search version selector.
    /// </summary>
    public string AvailableVersionLabel { get; }

    /// <summary>
    /// Gets accessible label for the PATH mode selector.
    /// </summary>
    public string PathModeLabel { get; }

    /// <summary>
    /// Gets accessible label for the legacy version strategy selector.
    /// </summary>
    public string LegacyStrategyLabel { get; }

    /// <summary>
    /// Gets localized <c>path.mode</c> selector items.
    /// </summary>
    public IReadOnlyList<PathModeOption> PathModeOptions { get; }

    /// <summary>
    /// Gets localized <c>legacyVersionFile.strategy</c> selector items.
    /// </summary>
    public IReadOnlyList<LegacyStrategyOption> LegacyStrategyOptions { get; }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        if (PluginsPanel.Visibility == Visibility.Visible)
        {
            PluginsSearchBox.Focus(FocusState.Programmatic);
        }
        else if (OverviewPanel.Visibility == Visibility.Visible)
        {
            OverviewSearchBox.Focus(FocusState.Programmatic);
        }
    }

    /// <inheritdoc />
    public Task RefreshAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (PluginsPanel.Visibility == Visibility.Visible && PluginsViewModel.LoadCommand.CanExecute(null))
        {
            return PluginsViewModel.LoadCommand.ExecuteAsync(null);
        }

        if (SettingsPanel.Visibility == Visibility.Visible && SettingsViewModel.LoadCommand.CanExecute(null))
        {
            return SettingsViewModel.LoadCommand.ExecuteAsync(null);
        }

        return OverviewViewModel.LoadCommand.CanExecute(null)
            ? OverviewViewModel.LoadCommand.ExecuteAsync(null)
            : Task.CompletedTask;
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
            SdksSubTab.Workbench => "Plugins",
            SdksSubTab.Settings => "Settings",
            _ => "Overview",
        };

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

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
            _pendingRequest = null;
            return;
        }

        if (SdksSelectorBar.SelectedItem is null && SdksSelectorBar.Items.Count > 0)
        {
            SdksSelectorBar.SelectedItem = SdksSelectorBar.Items[0];
        }

        if (!_overviewLoaded && OverviewViewModel.LoadCommand.CanExecute(null))
        {
            _overviewLoaded = true;
            _ = OverviewViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (_overviewSubscribed)
        {
            _overviewSubscribed = false;
            OverviewViewModel.PropertyChanged -= OnOverviewViewModelPropertyChanged;
        }

        if (_settingsSubscribed)
        {
            _settingsSubscribed = false;
            SettingsViewModel.PropertyChanged -= OnSettingsViewModelPropertyChanged;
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
        var selectedTag = sender.SelectedItem?.Tag as string ?? "Overview";
        OverviewPanel.Visibility = selectedTag == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        PluginsPanel.Visibility = selectedTag == "Plugins" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = selectedTag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        if (_disposed)
        {
            return;
        }

        if (selectedTag == "Overview")
        {
            TryReloadOverviewIfDirty();
        }
        else if (selectedTag == "Plugins" && !_pluginsLoaded && PluginsViewModel.LoadCommand.CanExecute(null))
        {
            _pluginsLoaded = true;
            _ = PluginsViewModel.LoadCommand.ExecuteAsync(null);
        }
        else if (selectedTag == "Settings" && !_settingsLoaded && SettingsViewModel.LoadCommand.CanExecute(null))
        {
            _settingsLoaded = true;
            _ = SettingsViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPluginsInventoryChanged(object? sender, EventArgs e)
    {
        _overviewDirty = true;
        if (!_disposed && OverviewPanel.Visibility == Visibility.Visible)
        {
            TryReloadOverviewIfDirty();
        }
    }

    private void OnOverviewViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SdksOverviewViewModel.IsLoading) &&
            !OverviewViewModel.IsLoading &&
            !_disposed &&
            OverviewPanel.Visibility == Visibility.Visible)
        {
            TryReloadOverviewIfDirty();
        }
    }

    private void TryReloadOverviewIfDirty()
    {
        if (!_disposed && _overviewDirty && OverviewViewModel.LoadCommand.CanExecute(null))
        {
            _overviewDirty = false;
            _ = OverviewViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnExportTomlClick(object sender, RoutedEventArgs e)
        => _ = PresentExportTomlDialogAsync();

    private async Task PresentExportTomlDialogAsync()
    {
        if (_disposed)
        {
            return;
        }

        using var dialogViewModel = OverviewViewModel.CreateExportDialogViewModel();
        while (!_disposed)
        {
            var result = await _dialogService.ShowContentDialogAsync(
                () => new ExportVfoxTomlDialog(dialogViewModel, _localization)).ConfigureAwait(true);
            if (_disposed || result != ContentDialogResult.Primary)
            {
                return;
            }

            if (await dialogViewModel.ExportAsync().ConfigureAwait(true))
            {
                if (dialogViewModel.LastResult is { } generated && !_disposed)
                {
                    OverviewViewModel.ReportExportSuccess(generated);
                }

                return;
            }
        }
    }

    private void OnOverviewUseGlobalClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxSdkVersionInfo versionInfo } &&
            OverviewViewModel.UseGlobalVersionCommand.CanExecute(versionInfo))
        {
            _ = OverviewViewModel.UseGlobalVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnOverviewUnuseGlobalClick(object sender, RoutedEventArgs e)
    {
        if (OverviewViewModel.SelectedSdk is { } sdk &&
            OverviewViewModel.UnuseGlobalVersionCommand.CanExecute(sdk))
        {
            _ = OverviewViewModel.UnuseGlobalVersionCommand.ExecuteAsync(sdk);
        }
    }

    private void OnOverviewReinstallDriftClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxDoctorIssue issue } &&
            OverviewViewModel.ReinstallDriftedSdkCommand.CanExecute(issue))
        {
            _ = OverviewViewModel.ReinstallDriftedSdkCommand.ExecuteAsync(issue);
        }
    }

    private void OnPluginRowUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxInstalledSdk sdk } &&
            PluginsViewModel.UpdatePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.UpdatePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnPluginRowRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxInstalledSdk sdk } &&
            PluginsViewModel.RemovePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.RemovePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnAvailablePluginAddClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxPluginInfo plugin } &&
            PluginsViewModel.AddPluginCommand.CanExecute(plugin))
        {
            _ = PluginsViewModel.AddPluginCommand.ExecuteAsync(plugin);
        }
    }

    private void OnAvailableVersionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AvailableVersionsComboBox.SelectedItem is string selected &&
            !string.Equals(PluginsViewModel.SelectedAvailableVersion, selected, StringComparison.Ordinal))
        {
            PluginsViewModel.SelectedAvailableVersion = selected;
        }
    }

    private void OnVersionRowUninstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxSdkVersionInfo versionInfo } &&
            PluginsViewModel.UninstallVersionCommand.CanExecute(versionInfo))
        {
            _ = PluginsViewModel.UninstallVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnAliasRowUnsetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxAliasEntry aliasEntry } &&
            PluginsViewModel.UnsetAliasCommand.CanExecute(aliasEntry))
        {
            _ = PluginsViewModel.UnsetAliasCommand.ExecuteAsync(aliasEntry);
        }
    }

    private void OnDetectedCandidateUseClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxLinkCandidate candidate } &&
            PluginsViewModel.SelectDetectedCandidateCommand.CanExecute(candidate))
        {
            PluginsViewModel.SelectDetectedCandidateCommand.Execute(candidate);
        }
    }

    private void OnCopyShellSnippetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShellHookSnippet snippet } &&
            SettingsViewModel.CopyShellSnippetCommand.CanExecute(snippet))
        {
            SettingsViewModel.CopyShellSnippetCommand.Execute(snippet);
        }
    }

    private void SyncSettingsCombos()
    {
        _isSyncingCombos = true;
        try
        {
            PathModeComboBox.SelectedItem =
                PathModeOptions.FirstOrDefault(o => o.Value == SettingsViewModel.PathMode) ?? PathModeOptions[0];
            LegacyStrategyComboBox.SelectedItem =
                LegacyStrategyOptions.FirstOrDefault(o => o.Value == SettingsViewModel.LegacyVersionFileStrategy) ?? LegacyStrategyOptions[0];
        }
        finally
        {
            _isSyncingCombos = false;
        }
    }

    private void OnSettingsViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VfoxSettingsViewModel.PathMode) or nameof(VfoxSettingsViewModel.LegacyVersionFileStrategy))
        {
            SyncSettingsCombos();
        }
    }

    private void OnPathModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || PathModeComboBox.SelectedItem is not PathModeOption option)
        {
            return;
        }

        SettingsViewModel.PathMode = option.Value;
    }

    private void OnLegacyStrategySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || LegacyStrategyComboBox.SelectedItem is not LegacyStrategyOption option)
        {
            return;
        }

        SettingsViewModel.LegacyVersionFileStrategy = option.Value;
    }
}
