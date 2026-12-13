using System.Collections.ObjectModel;
using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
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
/// Top-level <c>vfox</c> SDK management hub organized into three tabs:
/// SDK Workbench (Master-Detail rail + 4-subtab cockpit), Diagnostics &amp; PATH Conflicts,
/// and Config &amp; Shell Activation (linking centrally to unified Settings proxy controls).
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
    private bool _isSyncingCombos;
    private bool _isSyncingVfoxShell;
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

        PathModeLabel = _localization.GetStringOrFallback("Sdks_Settings_PathModeLabel", "PATH mode");
        LegacyStrategyLabel = _localization.GetStringOrFallback("Sdks_Settings_LegacyStrategyLabel", "Legacy strategy");
        CacheDurationLabel = _localization.GetStringOrFallback("SdksSettingsCacheDurationCombo.Header", "Remote version list cache duration");
        MoreActionsTooltip = _localization.GetStringOrFallback("Sdks_MoreActions_Tooltip", "More actions");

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

        CacheDurationOptions =
        [
            new CacheDurationOption("12h", _localization.GetStringOrFallback("Sdks_Settings_Cache_12h", "12h (default)")),
            new CacheDurationOption("24h", _localization.GetStringOrFallback("Sdks_Settings_Cache_24h", "24h (recommended)")),
            new CacheDurationOption("-1", _localization.GetStringOrFallback("Sdks_Settings_Cache_Never", "-1 (never expire)")),
            new CacheDurationOption("0", _localization.GetStringOrFallback("Sdks_Settings_Cache_Disabled", "0 (disable cache)")),
        ];

        InitializeComponent();
        SyncSettingsCombos();
        SyncVfoxShellSelector(SettingsViewModel.SelectedShellTab);
        OverviewViewModel.InventoryChanged += OnOverviewInventoryChanged;
        _overviewSubscribed = true;
        SettingsViewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
        _settingsSubscribed = true;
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

    /// <summary>
    /// Gets accessible label for the PATH mode selector.
    /// </summary>
    public string PathModeLabel { get; }

    /// <summary>
    /// Gets accessible label for the legacy version strategy selector.
    /// </summary>
    public string LegacyStrategyLabel { get; }

    /// <summary>
    /// Gets accessible label for the remote cache duration selector.
    /// </summary>
    public string CacheDurationLabel { get; }

    /// <summary>
    /// Gets localized tooltip and accessible name for overflow action buttons.
    /// </summary>
    public string MoreActionsTooltip { get; }

    /// <summary>
    /// Gets localized <c>path.mode</c> selector items.
    /// </summary>
    public IReadOnlyList<PathModeOption> PathModeOptions { get; }

    /// <summary>
    /// Gets localized <c>legacyVersionFile.strategy</c> selector items.
    /// </summary>
    public IReadOnlyList<LegacyStrategyOption> LegacyStrategyOptions { get; }

    /// <summary>
    /// Gets localized <c>cache.availableHookDuration</c> preset items (plus any custom loaded value).
    /// </summary>
    public ObservableCollection<CacheDurationOption> CacheDurationOptions { get; }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        if (WorkbenchPanel.Visibility == Visibility.Visible)
        {
            WorkbenchSearchBox.Focus(FocusState.Programmatic);
        }
    }

    /// <inheritdoc />
    public async Task RefreshAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (SettingsPanel.Visibility == Visibility.Visible && SettingsViewModel.LoadCommand.CanExecute(null))
        {
            await SettingsViewModel.LoadCommand.ExecuteAsync(null).ConfigureAwait(true);
            return;
        }

        if (DiagnosticsPanel.Visibility == Visibility.Visible && OverviewViewModel.RunDoctorCommand.CanExecute(null))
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
        var selectedTag = sender.SelectedItem?.Tag as string ?? "Workbench";
        WorkbenchPanel.Visibility = selectedTag == "Workbench" ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsPanel.Visibility = selectedTag == "Diagnostics" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = selectedTag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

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

    private void OnCockpitSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (CockpitInstalledPanel is null ||
            CockpitInstallPanel is null ||
            CockpitAliasesPanel is null ||
            CockpitExternalPanel is null)
        {
            return;
        }

        var tag = sender.SelectedItem?.Tag as string ?? "Installed";
        CockpitInstalledPanel.Visibility = tag == "Installed" ? Visibility.Visible : Visibility.Collapsed;
        CockpitInstallPanel.Visibility = tag == "Install" ? Visibility.Visible : Visibility.Collapsed;
        CockpitAliasesPanel.Visibility = tag == "Aliases" ? Visibility.Visible : Visibility.Collapsed;
        CockpitExternalPanel.Visibility = tag == "External" ? Visibility.Visible : Visibility.Collapsed;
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

    private void OnWorkbenchRefreshClick(object sender, RoutedEventArgs e)
        => _ = RefreshAsync();

    private void OnOpenAddPluginDialogClick(object sender, RoutedEventArgs e)
        => _ = PresentAddPluginDialogAsync();

    private async Task PresentAddPluginDialogAsync()
    {
        if (_disposed)
        {
            return;
        }

        _ = await _dialogService.ShowContentDialogAsync(
            () => new AddSdkPluginDialog(PluginsViewModel)).ConfigureAwait(true);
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
        var result = await _dialogService.ShowContentDialogAsync(
            () => new ExportVfoxTomlDialog(dialogViewModel, _localization)).ConfigureAwait(true);
        if (!_disposed && result == ContentDialogResult.Primary && dialogViewModel.LastResult is { } generated)
        {
            OverviewViewModel.ReportExportSuccess(generated);
        }
    }

    private void OnPluginsStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            PluginsViewModel.StatusMessage = null;
        }
    }

    private void OnOverviewStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            OverviewViewModel.StatusMessage = null;
        }
    }

    private void OnSettingsStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            SettingsViewModel.StatusMessage = null;
        }
    }

    private void OnSelectedPluginUpdateClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel.SelectedInstalledSdk is { } sdk &&
            PluginsViewModel.UpdatePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.UpdatePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnSelectedClearGlobalClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel.SelectedInstalledSdk is { } sdk &&
            OverviewViewModel.UnuseGlobalVersionCommand.CanExecute(sdk))
        {
            _ = OverviewViewModel.UnuseGlobalVersionCommand.ExecuteAsync(sdk);
        }
    }

    private void OnSelectedPluginRemoveClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel.SelectedInstalledSdk is { } sdk &&
            PluginsViewModel.RemovePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.RemovePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnVersionRowUseGlobalClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            OverviewViewModel.UseGlobalVersionCommand.CanExecute(versionInfo))
        {
            _ = OverviewViewModel.UseGlobalVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel.CopyVersionPathCommand.CanExecute(versionInfo))
        {
            _ = PluginsViewModel.CopyVersionPathCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowQuickAliasClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is not { } versionInfo)
        {
            return;
        }

        PluginsViewModel.NewAliasTargetVersion = versionInfo.Version;
        var aliasTab = CockpitSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, "Aliases", StringComparison.Ordinal));
        if (aliasTab is not null)
        {
            CockpitSelectorBar.SelectedItem = aliasTab;
        }

        AliasNameInputBox.Focus(FocusState.Programmatic);
    }

    private void OnVersionRowReinstallClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel.ReinstallVersionCommand.CanExecute(versionInfo))
        {
            _ = PluginsViewModel.ReinstallVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowUninstallClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel.UninstallVersionCommand.CanExecute(versionInfo))
        {
            _ = PluginsViewModel.UninstallVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnJumpToInstallTabClick(object sender, RoutedEventArgs e)
    {
        var installTab = CockpitSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, "Install", StringComparison.Ordinal));
        if (installTab is not null)
        {
            CockpitSelectorBar.SelectedItem = installTab;
        }
    }

    private static VfoxSdkVersionInfo? TryExtractVersionInfo(object sender)
        => sender switch
        {
            FrameworkElement { Tag: SdkInstalledVersionRowItem row } => row.VersionInfo,
            FrameworkElement { Tag: VfoxSdkVersionInfo versionInfo } => versionInfo,
            _ => null,
        };

    private void OnAvailableVersionInstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxRemoteVersionInfo remoteVersion } &&
            PluginsViewModel.InstallSpecificVersionCommand.CanExecute(remoteVersion.Version))
        {
            _ = PluginsViewModel.InstallSpecificVersionCommand.ExecuteAsync(remoteVersion.Version);
        }
    }

    private void OnManualVersionInstallClick(object sender, RoutedEventArgs e)
    {
        ManualInstallFlyout.Hide();
        if (PluginsViewModel.InstallVersionCommand.CanExecute(null))
        {
            _ = PluginsViewModel.InstallVersionCommand.ExecuteAsync(null);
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

    private void OnOverviewReinstallDriftClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxDoctorIssue issue } &&
            OverviewViewModel.ReinstallDriftedSdkCommand.CanExecute(issue))
        {
            _ = OverviewViewModel.ReinstallDriftedSdkCommand.ExecuteAsync(issue);
        }
    }

    private void OnConflictActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PathShadowConflict conflict } &&
            OverviewViewModel.OpenConflictTargetCommand.CanExecute(conflict))
        {
            OverviewViewModel.OpenConflictTargetCommand.Execute(conflict);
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

            var rawCache = SettingsViewModel.CacheAvailableHookDuration?.Trim();
            var effectiveCache = string.IsNullOrEmpty(rawCache) ? "12h" : rawCache;
            var cacheOption = CacheDurationOptions
                .FirstOrDefault(o => string.Equals(o.Value, effectiveCache, StringComparison.OrdinalIgnoreCase));
            if (cacheOption is not null)
            {
                CacheDurationComboBox.SelectedItem = cacheOption;
                CacheDurationComboBox.Text = cacheOption.Value;
            }
            else
            {
                CacheDurationComboBox.SelectedItem = null;
                CacheDurationComboBox.Text = effectiveCache;
            }
        }
        finally
        {
            _isSyncingCombos = false;
        }
    }

    private void OnSettingsViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VfoxSettingsViewModel.PathMode)
            or nameof(VfoxSettingsViewModel.LegacyVersionFileStrategy)
            or nameof(VfoxSettingsViewModel.CacheAvailableHookDuration))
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

    private void OnCacheDurationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || CacheDurationComboBox.SelectedItem is not CacheDurationOption option)
        {
            return;
        }

        SettingsViewModel.ApplyCustomCacheDurationInput(option.Value);
    }

    private void OnCacheDurationTextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (_isSyncingCombos)
        {
            return;
        }

        var raw = args.Text?.Trim() ?? string.Empty;
        var matchedPreset = CacheDurationOptions.FirstOrDefault(
            o => string.Equals(o.Value, raw, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(o.Label, raw, StringComparison.OrdinalIgnoreCase));
        if (matchedPreset is not null)
        {
            _isSyncingCombos = true;
            try
            {
                sender.SelectedItem = matchedPreset;
                sender.Text = matchedPreset.Value;
            }
            finally
            {
                _isSyncingCombos = false;
            }

            SettingsViewModel.ApplyCustomCacheDurationInput(matchedPreset.Value);
            args.Handled = true;
            return;
        }

        SettingsViewModel.ApplyCustomCacheDurationInput(raw);
        args.Handled = true;
    }

    private void OnVfoxShellSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingVfoxShell || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        var shellKind = tag switch
        {
            "GitBash" => ShellHookKind.GitBash,
            "Nushell" => ShellHookKind.Nushell,
            "CmdClink" => ShellHookKind.CmdClink,
            _ => ShellHookKind.PowerShell,
        };
        SettingsViewModel.SelectShellTabCommand.Execute(shellKind);
    }

    private void SyncVfoxShellSelector(ShellHookKind shellKind)
    {
        _isSyncingVfoxShell = true;
        try
        {
            var expectedTag = shellKind.ToString();
            var match = VfoxShellSelectorBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, expectedTag, StringComparison.Ordinal));
            if (match is not null)
            {
                VfoxShellSelectorBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingVfoxShell = false;
        }
    }
}
