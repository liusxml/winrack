using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Shell;

/// <summary>
/// Coordinates top-level desktop navigation, navigation update badges, corrupt-settings recovery warnings,
/// placeholder page mapping, and shell-level keyboard shortcuts.
/// </summary>
public sealed partial class MainShellViewModel : ObservableObject, IDisposable
{
    private static readonly FrozenDictionary<string, AppPageKey> PlaceholderDomainPages =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("Overview", AppPageKey.Overview),
            KeyValuePair.Create("Terminal", AppPageKey.Terminal),
            KeyValuePair.Create("Run", AppPageKey.Run),
            KeyValuePair.Create("Sdks", AppPageKey.Sdks),
            KeyValuePair.Create("AiCli", AppPageKey.AiCli),
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly INavigationService _navigationService;
    private readonly ILocalizationService _localizationService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ScoopWorkspaceStore? _scoopWorkspaceStore;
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
    /// <param name="scoopWorkspaceStore">Optional Scoop workspace store used to synchronize the Apps updates badge.</param>
    public MainShellViewModel(
        INavigationService navigationService,
        ILocalizationService localizationService,
        TaskDrawerViewModel taskDrawer,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher,
        ScoopWorkspaceStore? scoopWorkspaceStore = null)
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
        _scoopWorkspaceStore = scoopWorkspaceStore;

        _isInitializing = true;
        SelectedPage = AppPageKey.Overview;
        IsOnboardingFullScreen = false;
        HasCorruptSettingsWarning = false;
        StatusBannerMessage = null;
        IsInitialized = false;
        AppsUpdateBadgeCount = CountUpdatableApps(scoopWorkspaceStore?.CurrentSnapshot);
        _isInitializing = false;

        _navigationService.Navigated += OnNavigated;
        if (_scoopWorkspaceStore is not null)
        {
            _scoopWorkspaceStore.WorkspaceUpdated += OnWorkspaceUpdated;
        }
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
    /// Gets a value indicating whether the shell is currently hosting the cold-start embedded onboarding wizard
    /// in full-screen mode (hiding the navigation pane, global search trigger, and bottom console drawer).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorkbenchChrome))]
    public partial bool IsOnboardingFullScreen { get; set; }

    /// <summary>
    /// Gets a value indicating whether normal desktop workbench chrome (navigation pane, search, and console drawer)
    /// should be visible.
    /// </summary>
    public bool ShowWorkbenchChrome => !IsOnboardingFullScreen;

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
    /// Gets the count of unheld Scoop packages with newer local catalog versions for the Apps navigation badge.
    /// </summary>
    [ObservableProperty]
    public partial int AppsUpdateBadgeCount { get; set; }

    /// <summary>
    /// Loads startup settings status and opens the default <see cref="AppPageKey.Overview"/> landing page.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Asynchronous completion task.</returns>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => InitializeAsync(preloadedSettingsResult: null, cancellationToken);

    /// <summary>
    /// Initializes startup settings status using an optional preloaded settings result and opens the default
    /// <see cref="AppPageKey.Overview"/> landing page.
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

            if (_navigationService.CurrentParameter is null &&
                (_navigationService.CurrentPage == AppPageKey.Overview || _navigationService.CurrentPage == AppPageKey.Apps))
            {
                NavigateTo(AppPageKey.Overview);
            }

            IsInitialized = true;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Navigates to <paramref name="pageKey"/> with an optional typed deep-link <paramref name="parameter"/>.
    /// </summary>
    /// <param name="pageKey">Destination page key.</param>
    /// <param name="parameter">Optional typed deep-link navigation payload.</param>
    /// <returns><see langword="true"/> if navigation succeeded; otherwise <see langword="false"/>.</returns>
    public bool NavigateTo(AppPageKey pageKey, object? parameter)
    {
        if (_disposed)
        {
            return false;
        }

        var navigated = _navigationService.NavigateTo(pageKey, parameter);
        if (navigated)
        {
            UpdateOnboardingShellState(pageKey, parameter);
            SetSelectedPageWithoutNavigation(pageKey);
        }
        else
        {
            UpdateOnboardingShellState(_navigationService.CurrentPage, _navigationService.CurrentParameter);
            SetSelectedPageWithoutNavigation(ResolveSelectedPage(_navigationService.CurrentPage, _navigationService.CurrentParameter));
        }

        return navigated;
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
        if (_scoopWorkspaceStore is not null)
        {
            _scoopWorkspaceStore.WorkspaceUpdated -= OnWorkspaceUpdated;
        }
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
        => NavigateTo(pageKey, parameter: null);

    [RelayCommand]
    private void ToggleTaskDrawer()
        => TaskDrawer.ToggleDrawerVisibilityCommand.Execute(null);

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

    private void OnWorkspaceUpdated(object? sender, ScoopWorkspaceSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        var updateCount = CountUpdatableApps(snapshot);
        _ = _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (!_disposed)
            {
                AppsUpdateBadgeCount = updateCount;
            }
        });
    }

    private void OnNavigated(object? sender, AppNavigationEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        UpdateOnboardingShellState(e.PageKey, e.Parameter);
        SetSelectedPageWithoutNavigation(ResolveSelectedPage(e.PageKey, e.Parameter));
    }

    private void UpdateOnboardingShellState(AppPageKey pageKey, object? parameter)
    {
        IsOnboardingFullScreen =
            pageKey == AppPageKey.Onboarding &&
            parameter is OnboardingNavigationRequest { IsFullScreenColdStart: true };
    }

    private static int CountUpdatableApps(ScoopWorkspaceSnapshot? snapshot)
        => snapshot is null ? 0 : snapshot.InstalledApps.Count(static app => app.HasUpdate);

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
