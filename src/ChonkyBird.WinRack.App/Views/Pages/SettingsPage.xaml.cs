using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a <see cref="WinRackLanguage"/> preference with its localized label.
/// </summary>
/// <param name="Value">Language enum value.</param>
/// <param name="Label">Localized language label.</param>
public sealed record LanguageOption(WinRackLanguage Value, string Label);

/// <summary>
/// Manages theme, language, Scoop root overrides, unified Scoop + <c>vfox</c> network proxy configuration,
/// diagnostic paths, manual updates, and expandable <see cref="IChangeJournal"/> rollback snapshots.
/// </summary>
public sealed partial class SettingsPage : Page, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly ThemeService _themeService;
    private readonly ScoopWatcherController _watcherController;
    private readonly INavigationService _navigationService;
    private SettingsNavigationRequest? _pendingRequest;
    private bool _isSyncingSelectors;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsPage"/> class.
    /// </summary>
    public SettingsPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        ViewModel = services.GetRequiredService<SettingsViewModel>();
        _themeService = services.GetRequiredService<ThemeService>();
        _watcherController = services.GetRequiredService<ScoopWatcherController>();
        _navigationService = services.GetRequiredService<INavigationService>();

        var localization = services.GetRequiredService<ILocalizationService>();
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
        SyncProxyModeSelection();
        SyncClassicContextMenuToggle();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient Settings ViewModel backing this page.
    /// </summary>
    public SettingsViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized language selector options.
    /// </summary>
    public IReadOnlyList<LanguageOption> LanguageOptions { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.LoadCommand.CanExecute(null)
            ? ViewModel.LoadCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is SettingsNavigationRequest request)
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
        if (parameter is not SettingsNavigationRequest request || string.IsNullOrWhiteSpace(request.FocusSection))
        {
            return;
        }

        _pendingRequest = null;
        var section = request.FocusSection.Trim();
        if (string.Equals(section, "proxy", StringComparison.OrdinalIgnoreCase))
        {
            UnifiedProxyCard.StartBringIntoView();
            if (ViewModel.IsCustomProxyMode)
            {
                UnifiedProxyUrlBox.Focus(FocusState.Programmatic);
            }
            else
            {
                ProxyModeSelectorBar.Focus(FocusState.Programmatic);
            }
        }
        else if (string.Equals(section, "rollback", StringComparison.OrdinalIgnoreCase))
        {
            SnapshotsSectionHeading.StartBringIntoView();
        }
        else if (string.Equals(section, "scoop-root", StringComparison.OrdinalIgnoreCase))
        {
            ScoopRootCard.StartBringIntoView();
        }
    }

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

        if (ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
        }

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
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
            ViewModel.LoadCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            ViewModel.StatusMessage = null;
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

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.SelectedProxyMode), StringComparison.Ordinal))
        {
            SyncProxyModeSelection();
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
        if (ThemeSelectorBar is null)
        {
            return;
        }

        _isSyncingSelectors = true;
        try
        {
            var tag = ViewModel.SelectedTheme.ToString();
            var match = ThemeSelectorBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
            if (match is not null)
            {
                ThemeSelectorBar.SelectedItem = match;
            }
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

    private void SyncProxyModeSelection()
    {
        if (ProxyModeSelectorBar is null)
        {
            return;
        }

        _isSyncingSelectors = true;
        try
        {
            var tag = ViewModel.SelectedProxyMode.ToString();
            var match = ProxyModeSelectorBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
            if (match is not null)
            {
                ProxyModeSelectorBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingSelectors = false;
        }
    }

    private void OnProxyModeSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingSelectors || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        if (Enum.TryParse<WinRackProxyMode>(tag, out var mode) && ViewModel.SelectedProxyMode != mode)
        {
            ViewModel.SelectedProxyMode = mode;
        }
    }

    private void OnThemeSelectorBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingSelectors || !ViewModel.HasLoaded || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        if (Enum.TryParse<WinRackTheme>(tag, out var theme) && ViewModel.SelectedTheme != theme)
        {
            ViewModel.SelectedTheme = theme;
            _themeService.ApplyTheme(theme);
        }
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
        => _navigationService.NavigateTo(
            AppPageKey.Onboarding,
            new OnboardingNavigationRequest(IsFullScreenColdStart: false));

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
