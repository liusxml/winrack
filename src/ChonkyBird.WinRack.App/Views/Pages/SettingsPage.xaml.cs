using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a <see cref="WinRackTheme"/> preference with its localized label.
/// </summary>
/// <param name="Value">Theme enum value.</param>
/// <param name="Label">Localized theme label.</param>
public sealed record ThemeOption(WinRackTheme Value, string Label);

/// <summary>
/// Display option pairing a <see cref="WinRackLanguage"/> preference with its localized label.
/// </summary>
/// <param name="Value">Language enum value.</param>
/// <param name="Label">Localized language label.</param>
public sealed record LanguageOption(WinRackLanguage Value, string Label);

/// <summary>
/// Manages theme, language, Scoop root overrides, diagnostic paths, manual updates, and rollback snapshots.
/// </summary>
public sealed partial class SettingsPage : Page, IRefreshablePage
{
    private readonly ThemeService _themeService;
    private readonly ScoopWatcherController _watcherController;
    private readonly App _app;
    private bool _isSyncingSelectors;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsPage"/> class.
    /// </summary>
    public SettingsPage()
    {
        _app = App.CurrentInstance;
        var services = _app.Services;
        ViewModel = services.GetRequiredService<SettingsViewModel>();
        _themeService = services.GetRequiredService<ThemeService>();
        _watcherController = services.GetRequiredService<ScoopWatcherController>();

        var localization = services.GetRequiredService<ILocalizationService>();
        ThemeOptions =
        [
            new ThemeOption(WinRackTheme.System, localization.GetStringOrFallback("Settings_Theme_System", "Follow Windows")),
            new ThemeOption(WinRackTheme.Light, localization.GetStringOrFallback("Settings_Theme_Light", "Light")),
            new ThemeOption(WinRackTheme.Dark, localization.GetStringOrFallback("Settings_Theme_Dark", "Dark")),
        ];

        LanguageOptions =
        [
            new LanguageOption(WinRackLanguage.System, localization.GetStringOrFallback("Settings_Language_System", "Follow System")),
            new LanguageOption(WinRackLanguage.ZhCn, localization.GetStringOrFallback("Settings_Language_ZhCn", "简体中文 (zh-CN)")),
            new LanguageOption(WinRackLanguage.EnUs, localization.GetStringOrFallback("Settings_Language_EnUs", "English (en-US)")),
            new LanguageOption(WinRackLanguage.ZhTw, localization.GetStringOrFallback("Settings_Language_ZhTw", "繁體中文 (zh-TW)")),
        ];

        InitializeComponent();
        SyncThemeSelection();
        SyncLanguageSelection();
        SyncClassicContextMenuToggle();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the singleton Settings ViewModel backing this page.
    /// </summary>
    public SettingsViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized theme selector options.
    /// </summary>
    public IReadOnlyList<ThemeOption> ThemeOptions { get; }

    /// <summary>
    /// Gets the localized language selector options.
    /// </summary>
    public IReadOnlyList<LanguageOption> LanguageOptions { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.LoadCommand.CanExecute(null)
            ? ViewModel.LoadCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribed = true;
        }

        if (ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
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
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.SelectedTheme), StringComparison.Ordinal))
        {
            _themeService.ApplyTheme(ViewModel.SelectedTheme);
            SyncThemeSelection();
            return;
        }

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.SelectedLanguage), StringComparison.Ordinal))
        {
            SyncLanguageSelection();
            return;
        }

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.ResolvedScoopRoot), StringComparison.Ordinal))
        {
            _watcherController.ApplyRoot(ViewModel.ResolvedScoopRoot);
            return;
        }

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.IsContextMenuRegistered), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(SettingsViewModel.EnableClassicContextMenu), StringComparison.Ordinal))
        {
            SyncClassicContextMenuToggle();
        }
    }

    private void SyncThemeSelection()
    {
        _isSyncingSelectors = true;
        try
        {
            ThemeComboBox.SelectedItem = ThemeOptions.FirstOrDefault(o => o.Value == ViewModel.SelectedTheme) ?? ThemeOptions[0];
        }
        finally
        {
            _isSyncingSelectors = false;
        }
    }

    private void SyncLanguageSelection()
    {
        _isSyncingSelectors = true;
        try
        {
            LanguageComboBox.SelectedItem = LanguageOptions.FirstOrDefault(o => o.Value == ViewModel.SelectedLanguage) ?? LanguageOptions[0];
        }
        finally
        {
            _isSyncingSelectors = false;
        }
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelectors || !ViewModel.HasLoaded || ThemeComboBox.SelectedItem is not ThemeOption option)
        {
            return;
        }

        ViewModel.SelectedTheme = option.Value;
        _themeService.ApplyTheme(option.Value);
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelectors || !ViewModel.HasLoaded || LanguageComboBox.SelectedItem is not LanguageOption option)
        {
            return;
        }

        ViewModel.SelectedLanguage = option.Value;
    }

    private void OnRollbackSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChangeSnapshot snapshot } &&
            ViewModel.RollbackSnapshotCommand.CanExecute(snapshot))
        {
            _ = ViewModel.RollbackSnapshotCommand.ExecuteAsync(snapshot);
        }
    }

    private void OnRunOnboardingClick(object sender, RoutedEventArgs e)
        => _app.ShowOnboardingWindow();

    private void SyncClassicContextMenuToggle()
    {
        _isSyncingSelectors = true;
        try
        {
            ClassicContextMenuToggle.IsOn = ViewModel.IsContextMenuRegistered;
        }
        finally
        {
            _isSyncingSelectors = false;
        }
    }

    private async void OnClassicContextMenuToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncingSelectors || !ViewModel.HasLoaded)
        {
            return;
        }

        var desired = ClassicContextMenuToggle.IsOn;
        if (desired == ViewModel.IsContextMenuRegistered)
        {
            return;
        }

        if (ViewModel.SetClassicContextMenuCommand.CanExecute(desired))
        {
            await ViewModel.SetClassicContextMenuCommand.ExecuteAsync(desired).ConfigureAwait(true);
        }

        if (_subscribed)
        {
            SyncClassicContextMenuToggle();
        }
    }
}
