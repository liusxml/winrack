using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Shell;

/// <summary>
/// Coordinates top-level desktop navigation, corrupt-settings recovery warnings,
/// Phase 1 placeholder routing, and shell-level keyboard shortcuts.
/// </summary>
public sealed partial class MainShellViewModel : ObservableObject, IDisposable
{
    private static readonly FrozenDictionary<AppPageKey, PlaceholderNavigationRequest> PlaceholderRoutes =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create(AppPageKey.Run, new PlaceholderNavigationRequest("Run", "Phase 2")),
            KeyValuePair.Create(AppPageKey.Sdks, new PlaceholderNavigationRequest("Sdks", "Phase 3")),
            KeyValuePair.Create(AppPageKey.AiCli, new PlaceholderNavigationRequest("AiCli", "Phase 4")),
        ]);

    private static readonly FrozenDictionary<string, AppPageKey> PlaceholderDomainPages =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("Run", AppPageKey.Run),
            KeyValuePair.Create("Sdks", AppPageKey.Sdks),
            KeyValuePair.Create("AiCli", AppPageKey.AiCli),
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly INavigationService _navigationService;
    private readonly ILocalizationService _localizationService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly bool _isInitializing;
    private bool _syncingSelection;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="MainShellViewModel"/>.
    /// </summary>
    /// <param name="navigationService">Shell navigation service.</param>
    /// <param name="localizationService">Host UI localization provider.</param>
    /// <param name="taskDrawer">Shared bottom task output drawer ViewModel.</param>
    /// <param name="settingsStore">Settings persistence store.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public MainShellViewModel(
        INavigationService navigationService,
        ILocalizationService localizationService,
        TaskDrawerViewModel taskDrawer,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(navigationService);
        ArgumentNullException.ThrowIfNull(localizationService);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _navigationService = navigationService;
        _localizationService = localizationService;
        TaskDrawer = taskDrawer;
        _settingsStore = settingsStore;
        _uiDispatcher = uiDispatcher;

        _isInitializing = true;
        SelectedPage = AppPageKey.Apps;
        HasCorruptSettingsWarning = false;
        StatusBannerMessage = null;
        IsInitialized = false;
        _isInitializing = false;

        _navigationService.Navigated += OnNavigated;
    }

    /// <summary>
    /// Gets the shared bottom task drawer ViewModel.
    /// </summary>
    public TaskDrawerViewModel TaskDrawer { get; }

    /// <summary>
    /// Gets or sets the currently highlighted top-level navigation destination.
    /// </summary>
    [ObservableProperty]
    public partial AppPageKey SelectedPage { get; set; }

    /// <summary>
    /// Gets a value indicating whether corrupt settings recovery occurred at startup.
    /// </summary>
    [ObservableProperty]
    public partial bool HasCorruptSettingsWarning { get; set; }

    /// <summary>
    /// Gets an optional informational or recovery banner message displayed at the top of the shell.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusBannerMessage { get; set; }

    /// <summary>
    /// Gets a value indicating whether startup initialization has completed.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInitialized { get; set; }

    /// <summary>
    /// Loads startup settings status and opens the default <see cref="AppPageKey.Apps"/> landing page.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Asynchronous completion task.</returns>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => InitializeAsync(preloadedSettingsResult: null, cancellationToken);

    /// <summary>
    /// Initializes startup settings status using an optional preloaded settings result and opens the default
    /// <see cref="AppPageKey.Apps"/> landing page.
    /// </summary>
    /// <param name="preloadedSettingsResult">Optional preloaded startup settings result preserving corrupt-file recovery metadata.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Asynchronous completion task.</returns>
    public async Task InitializeAsync(
        WinRackResult<SettingsLoadResult>? preloadedSettingsResult,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var settingsResult = preloadedSettingsResult
            ?? await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (settingsResult.TryGetSuccess(out var loaded))
            {
                HasCorruptSettingsWarning = loaded.RecoveredFromCorruption;
                if (loaded.RecoveredFromCorruption)
                {
                    var backupPath = loaded.CorruptBackupPath ?? string.Empty;
                    StatusBannerMessage = _localizationService.FormatOrFallback(
                        "Shell_CorruptSettingsRecovered",
                        $"Corrupted settings were backed up to {backupPath} and reset to defaults.",
                        backupPath);
                }
            }
            else if (settingsResult.TryGetFailure(out var failure))
            {
                HasCorruptSettingsWarning = true;
                StatusBannerMessage = failure.Detail ?? failure.Code.ToString();
            }

            if (_navigationService.CurrentPage == AppPageKey.Apps && _navigationService.CurrentParameter is null)
            {
                NavigateTo(AppPageKey.Apps);
            }

            IsInitialized = true;
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _navigationService.Navigated -= OnNavigated;
    }

    partial void OnSelectedPageChanged(AppPageKey value)
    {
        if (_isInitializing || _syncingSelection)
        {
            return;
        }

        NavigateTo(value);
    }

    [RelayCommand]
    private void NavigateTo(AppPageKey pageKey)
    {
        if (_disposed)
        {
            return;
        }

        var navigated = PlaceholderRoutes.TryGetValue(pageKey, out var placeholderRequest)
            ? _navigationService.NavigateTo(AppPageKey.Placeholder, placeholderRequest)
            : _navigationService.NavigateTo(pageKey);

        SetSelectedPageWithoutNavigation(navigated
            ? pageKey
            : ResolveSelectedPage(_navigationService.CurrentPage, _navigationService.CurrentParameter));
    }

    [RelayCommand]
    private void DismissStatusBanner()
    {
        HasCorruptSettingsWarning = false;
        StatusBannerMessage = null;
    }

    [RelayCommand]
    private void HandleEscapeKey()
    {
        if (TaskDrawer.IsExpanded)
        {
            TaskDrawer.IsExpanded = false;
        }
    }

    private void OnNavigated(object? sender, AppNavigationEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SetSelectedPageWithoutNavigation(ResolveSelectedPage(e.PageKey, e.Parameter));
    }

    private static AppPageKey ResolveSelectedPage(AppPageKey pageKey, object? parameter)
    {
        if (pageKey == AppPageKey.Placeholder &&
            parameter is PlaceholderNavigationRequest request &&
            PlaceholderDomainPages.TryGetValue(request.FeatureDomainKey, out var mappedPage))
        {
            return mappedPage;
        }

        return pageKey;
    }

    private void SetSelectedPageWithoutNavigation(AppPageKey pageKey)
    {
        _syncingSelection = true;
        SelectedPage = pageKey;
        _syncingSelection = false;
    }
}
