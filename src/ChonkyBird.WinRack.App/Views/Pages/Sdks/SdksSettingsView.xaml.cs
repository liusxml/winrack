using System.Collections.ObjectModel;
using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages.Sdks;

/// <summary>
/// Deferred Config &amp; Shell Activation tab for <see cref="SdksPage"/>.
/// </summary>
public sealed partial class SdksSettingsView : UserControl
{
    /// <summary>
    /// Identifies the <see cref="SettingsViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SettingsViewModelProperty =
        DependencyProperty.Register(
            nameof(SettingsViewModel),
            typeof(VfoxSettingsViewModel),
            typeof(SdksSettingsView),
            new PropertyMetadata(null, OnSettingsViewModelChanged));

    private VfoxSettingsViewModel? _subscribedViewModel;
    private bool _isSyncingCombos;
    private bool _isSyncingVfoxShell;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdksSettingsView"/> class.
    /// </summary>
    public SdksSettingsView()
    {
        var localization = App.CurrentInstance.Services.GetRequiredService<ILocalizationService>();
        PathModeLabel = localization.GetStringOrFallback("Sdks_Settings_PathModeLabel", "PATH mode");
        LegacyStrategyLabel = localization.GetStringOrFallback("Sdks_Settings_LegacyStrategyLabel", "Legacy strategy");
        CacheDurationLabel = localization.GetStringOrFallback("SdksSettingsCacheDurationCombo.Header", "Remote version list cache duration");

        PathModeOptions =
        [
            new PathModeOption(VfoxPathMode.Baseline, localization.GetStringOrFallback("Sdks_Settings_PathMode_Baseline", "Baseline (recommended)")),
            new PathModeOption(VfoxPathMode.Legacy, localization.GetStringOrFallback("Sdks_Settings_PathMode_Legacy", "Legacy")),
            new PathModeOption(VfoxPathMode.Aggressive, localization.GetStringOrFallback("Sdks_Settings_PathMode_Aggressive", "Aggressive")),
        ];

        LegacyStrategyOptions =
        [
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.LatestInstalled, localization.GetStringOrFallback("Sdks_Settings_Legacy_LatestInstalled", "Latest installed")),
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.LatestAvailable, localization.GetStringOrFallback("Sdks_Settings_Legacy_LatestAvailable", "Latest available")),
            new LegacyStrategyOption(VfoxLegacyVersionStrategy.Specified, localization.GetStringOrFallback("Sdks_Settings_Legacy_Specified", "Exact specified")),
        ];

        CacheDurationOptions =
        [
            new CacheDurationOption("12h", localization.GetStringOrFallback("Sdks_Settings_Cache_12h", "12h (default)")),
            new CacheDurationOption("24h", localization.GetStringOrFallback("Sdks_Settings_Cache_24h", "24h (recommended)")),
            new CacheDurationOption("-1", localization.GetStringOrFallback("Sdks_Settings_Cache_Never", "-1 (never expire)")),
            new CacheDurationOption("0", localization.GetStringOrFallback("Sdks_Settings_Cache_Disabled", "0 (disable cache)")),
        ];

        InitializeComponent();
        Loaded += OnViewLoaded;
        Unloaded += OnViewUnloaded;
    }

    /// <summary>
    /// Gets or sets the <c>vfox</c> settings and shell-hook ViewModel.
    /// </summary>
    public VfoxSettingsViewModel? SettingsViewModel
    {
        get => (VfoxSettingsViewModel?)GetValue(SettingsViewModelProperty);
        set => SetValue(SettingsViewModelProperty, value);
    }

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
    /// Gets localized <c>path.mode</c> selector items.
    /// </summary>
    public IReadOnlyList<PathModeOption> PathModeOptions { get; }

    /// <summary>
    /// Gets localized <c>legacyVersionFile.strategy</c> selector items.
    /// </summary>
    public IReadOnlyList<LegacyStrategyOption> LegacyStrategyOptions { get; }

    /// <summary>
    /// Gets localized <c>cache.availableHookDuration</c> preset items.
    /// </summary>
    public ObservableCollection<CacheDurationOption> CacheDurationOptions { get; }

    private static void OnSettingsViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SdksSettingsView view)
        {
            view.AttachViewModel(e.NewValue as VfoxSettingsViewModel);
            view.Bindings.Update();
        }
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
        => AttachViewModel(SettingsViewModel);

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
        => DetachViewModel();

    private void AttachViewModel(VfoxSettingsViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel))
        {
            if (viewModel is not null)
            {
                SyncSettingsCombos(viewModel);
                SyncVfoxShellSelector(viewModel.SelectedShellTab);
            }

            return;
        }

        DetachViewModel();
        if (viewModel is null)
        {
            return;
        }

        _subscribedViewModel = viewModel;
        _subscribedViewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
        SyncSettingsCombos(viewModel);
        SyncVfoxShellSelector(viewModel.SelectedShellTab);
    }

    private void DetachViewModel()
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnSettingsViewModelPropertyChanged;
            _subscribedViewModel = null;
        }
    }

    private void OnSettingsStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (SettingsViewModel is not null && args.Reason == InfoBarCloseReason.CloseButton)
        {
            SettingsViewModel.StatusMessage = null;
        }
    }

    private void SyncSettingsCombos(VfoxSettingsViewModel viewModel)
    {
        _isSyncingCombos = true;
        try
        {
            PathModeComboBox.SelectedItem =
                PathModeOptions.FirstOrDefault(o => o.Value == viewModel.PathMode) ?? PathModeOptions[0];
            LegacyStrategyComboBox.SelectedItem =
                LegacyStrategyOptions.FirstOrDefault(o => o.Value == viewModel.LegacyVersionFileStrategy) ?? LegacyStrategyOptions[0];

            var rawCache = viewModel.CacheAvailableHookDuration.Trim();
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
        if (SettingsViewModel is not { } vm)
        {
            return;
        }

        if (e.PropertyName is nameof(VfoxSettingsViewModel.PathMode)
            or nameof(VfoxSettingsViewModel.LegacyVersionFileStrategy)
            or nameof(VfoxSettingsViewModel.CacheAvailableHookDuration))
        {
            SyncSettingsCombos(vm);
        }
        else if (e.PropertyName == nameof(VfoxSettingsViewModel.SelectedShellTab))
        {
            SyncVfoxShellSelector(vm.SelectedShellTab);
        }
    }

    private void OnPathModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || SettingsViewModel is null || PathModeComboBox.SelectedItem is not PathModeOption option)
        {
            return;
        }

        SettingsViewModel.PathMode = option.Value;
    }

    private void OnLegacyStrategySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || SettingsViewModel is null || LegacyStrategyComboBox.SelectedItem is not LegacyStrategyOption option)
        {
            return;
        }

        SettingsViewModel.LegacyVersionFileStrategy = option.Value;
    }

    private void OnCacheDurationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingCombos || SettingsViewModel is null || CacheDurationComboBox.SelectedItem is not CacheDurationOption option)
        {
            return;
        }

        SettingsViewModel.ApplyCustomCacheDurationInput(option.Value);
    }

    private void OnCacheDurationTextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (_isSyncingCombos || SettingsViewModel is null)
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
        if (_isSyncingVfoxShell || SettingsViewModel is null || sender.SelectedItem?.Tag is not string tag)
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
