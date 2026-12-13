using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.App.Views.Pages;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinUIEx;

namespace ChonkyBird.WinRack.App.Views.Windows;

/// <summary>
/// Primary desktop shell window hosting navigation, keyboard shortcuts, Scoop monitoring, and the task drawer.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const double MinWindowWidthDip = 640.0;
    private const double MinWindowHeightDip = 600.0;
    private const double DefaultWindowWidthDip = 1200.0;
    private const double DefaultWindowHeightDip = 760.0;

    private readonly NavigationService _navigationService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly ScoopFileWatcher _scoopFileWatcher;
    private readonly ScoopWatcherController _watcherController;
    private readonly IDialogService _dialogService;
    private readonly ILocalizationService _localizationService;

    private readonly Queue<string> _pendingAddLaunchTargets = new();
    private OverlappedPresenter? _presenter;
    private XamlRoot? _trackedXamlRoot;
    private RectInt32? _lastNormalBounds;
    private double _lastAppliedScale;
    private bool _isSyncingNavigation;
    private bool _isCloseConfirmationOpen;
    private bool _isGlobalSearchOpen;
    private bool _isClosingDrainInProgress;
    private bool _isShellInitialized;
    private bool _isDrainingAddLaunchQueue;
    private bool _wasOnOnboardingPage;
    private bool _allowClose;
    private bool _unhooked;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class.
    /// </summary>
    /// <param name="viewModel">Shell ViewModel.</param>
    /// <param name="navigationService">WinUI frame navigation service.</param>
    /// <param name="settingsStore">Settings persistence store.</param>
    /// <param name="scoopPathResolver">Scoop installation root resolver.</param>
    /// <param name="scoopFileWatcher">Foreground Scoop directory monitor.</param>
    /// <param name="watcherController">Generational controller for the Scoop file watcher.</param>
    /// <param name="dialogService">Desktop confirmation dialog service.</param>
    /// <param name="localizationService">Localized UI string provider.</param>
    public MainWindow(
        MainShellViewModel viewModel,
        NavigationService navigationService,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        ScoopFileWatcher scoopFileWatcher,
        ScoopWatcherController watcherController,
        IDialogService dialogService,
        ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(navigationService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopFileWatcher);
        ArgumentNullException.ThrowIfNull(watcherController);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(localizationService);

        ViewModel = viewModel;
        _navigationService = navigationService;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _scoopFileWatcher = scoopFileWatcher;
        _watcherController = watcherController;
        _dialogService = dialogService;
        _localizationService = localizationService;

        GlobalSearchButtonLabel = _localizationService.GetStringOrFallback(
            "TitleBar_Search_AccessibleName",
            "Open global search (Ctrl+K)");
        ConsoleButtonLabel = _localizationService.GetStringOrFallback(
            "TitleBar_Console_Tooltip",
            "Toggle task console drawer (Ctrl+`)");
        ShortcutsHelpLabel = _localizationService.GetStringOrFallback(
            "TitleBar_Shortcuts_Tooltip",
            "Keyboard shortcuts");
        NavAiCliLabel = _localizationService.GetStringOrFallback(
            "NavAiCliItem.Content",
            "WinRackMcp");
        NavAiCliBetaLabel = _localizationService.GetStringOrFallback(
            "AiCliBetaBadge.Text",
            "Beta");
        NavAiCliAccessibleName = $"{NavAiCliLabel} {NavAiCliBetaLabel}";

        InitializeComponent();
        var consoleAccelerator = new KeyboardAccelerator
        {
            Key = (VirtualKey)192,
            Modifiers = VirtualKeyModifiers.Control,
        };
        consoleAccelerator.Invoked += OnConsoleShortcutInvoked;
        RootLayout.KeyboardAccelerators.Add(consoleAccelerator);

        Title = "WinRack";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppIconService.ApplyWindowIcon(this);

        _navigationService.Attach(ContentFrame);
        _navigationService.Navigated += OnNavigationServiceNavigated;
        _scoopFileWatcher.ExternalChangeDetected += OnScoopExternalChangeDetected;

        ConfigureWindowPlacement();
        RootLayout.Loaded += OnRootLayoutLoaded;
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// Gets the root shell ViewModel.
    /// </summary>
    public MainShellViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized accessibility name for the title bar global search button.
    /// </summary>
    public string GlobalSearchButtonLabel { get; }

    /// <summary>
    /// Gets the localized tooltip and accessibility name for the title bar console toggle button.
    /// </summary>
    public string ConsoleButtonLabel { get; }

    /// <summary>
    /// Gets the localized tooltip and accessibility name for the keyboard shortcuts help button.
    /// </summary>
    public string ShortcutsHelpLabel { get; }

    /// <summary>
    /// Gets the localized sidebar label for the WinRackMcp navigation item.
    /// </summary>
    public string NavAiCliLabel { get; }

    /// <summary>
    /// Gets the localized Beta badge text displayed beside the WinRackMcp navigation label.
    /// </summary>
    public string NavAiCliBetaLabel { get; }

    /// <summary>
    /// Gets the localized accessibility name for the WinRackMcp navigation item.
    /// </summary>
    public string NavAiCliAccessibleName { get; }

    /// <summary>
    /// Initializes the shell ViewModel, selects the initial destination (including full-screen cold-start onboarding
    /// when <paramref name="startColdStartOnboarding"/> is <see langword="true"/>), and starts Scoop monitoring.
    /// </summary>
    /// <param name="initialSettingsResult">Optional startup settings result preserving corrupt recovery metadata.</param>
    /// <param name="startColdStartOnboarding">When <see langword="true"/>, opens the embedded onboarding page in full-screen cold-start mode.</param>
    /// <returns>A task representing asynchronous shell initialization.</returns>
    public async Task InitializeShellAsync(
        WinRackResult<SettingsLoadResult>? initialSettingsResult = null,
        bool startColdStartOnboarding = false)
    {
        if (startColdStartOnboarding)
        {
            ViewModel.NavigateTo(AppPageKey.Onboarding, new OnboardingNavigationRequest(IsFullScreenColdStart: true));
        }

        await ViewModel.InitializeAsync(initialSettingsResult).ConfigureAwait(true);
        if (_allowClose || _isClosingDrainInProgress)
        {
            return;
        }

        if (ContentFrame.Content is null)
        {
            ViewModel.NavigateToCommand.Execute(AppPageKey.Overview);
        }
        else
        {
            SyncNavigationSelection(ViewModel.SelectedPage);
        }

        await RefreshScoopWatcherRootAsync(initialSettingsResult).ConfigureAwait(true);

        if (!_allowClose && !_isClosingDrainInProgress)
        {
            _isShellInitialized = true;
            if (_pendingAddLaunchTargets.Count > 0)
            {
                await DrainAddLaunchQueueAsync().ConfigureAwait(true);
            }
        }
    }

    private async Task RefreshScoopWatcherRootAsync(WinRackResult<SettingsLoadResult>? preloadedSettingsResult = null)
    {
        var watcherGen = _watcherController.CaptureGeneration();
        var roots = await Task.Run(async () =>
        {
            var loaded = preloadedSettingsResult ?? await _settingsStore.LoadAsync().ConfigureAwait(false);
            var settings = loaded.TryGetSuccess(out var result) ? result.Settings : null;
            return _scoopPathResolver.Resolve(settings);
        }).ConfigureAwait(true);

        if (!_allowClose && !_isClosingDrainInProgress)
        {
            var resolvedUserRoot = roots.TryGetSuccess(out var resolved) &&
                resolved.UserRootExists &&
                !string.IsNullOrWhiteSpace(resolved.UserRoot)
                    ? resolved.UserRoot
                    : null;
            _watcherController.ApplyRoot(resolvedUserRoot, expectedGeneration: watcherGen);
        }
    }

    /// <summary>
    /// Enqueues a target passed via Explorer <c>--add-launch</c> activation so the Run add-shortcut modal
    /// opens sequentially after any active modal completes.
    /// </summary>
    /// <param name="targetPath">Normalized local file, shortcut, or directory path.</param>
    internal void EnqueueAddLaunchTarget(string targetPath)
    {
        if (_allowClose || _isClosingDrainInProgress || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        _pendingAddLaunchTargets.Enqueue(targetPath.Trim());
        if (_isShellInitialized && !_isDrainingAddLaunchQueue)
        {
            _ = DrainAddLaunchQueueAsync();
        }
    }

    private async Task DrainAddLaunchQueueAsync()
    {
        if (_isDrainingAddLaunchQueue)
        {
            return;
        }

        _isDrainingAddLaunchQueue = true;
        try
        {
            while (!_allowClose &&
                   !_isClosingDrainInProgress &&
                   _pendingAddLaunchTargets.TryPeek(out var targetPath))
            {
                if (ContentFrame.Content is not RunPage)
                {
                    ViewModel.NavigateToCommand.Execute(AppPageKey.Run);
                }

                if (ContentFrame.Content is not RunPage runPage)
                {
                    break;
                }

                var presented = await runPage.PresentAddShortcutDialogAsync(targetPath).ConfigureAwait(true);
                if (presented)
                {
                    _pendingAddLaunchTargets.TryDequeue(out _);
                    continue;
                }

                if (ContentFrame.Content is RunPage currentRunPage && !ReferenceEquals(currentRunPage, runPage))
                {
                    continue;
                }

                break;
            }
        }
        finally
        {
            _isDrainingAddLaunchQueue = false;
        }
    }

    private void ConfigureWindowPlacement()
    {
        _presenter = AppWindow.Presenter as OverlappedPresenter;
        var scale = ResolveCurrentScale();
        ApplyMinimumWindowSize(scale);
        var minWidth = (int)Math.Ceiling(MinWindowWidthDip * scale);
        var minHeight = (int)Math.Ceiling(MinWindowHeightDip * scale);

        var loaded = Program.InitialSettingsLoadResult ?? _settingsStore.LoadSync();
        if (loaded.TryGetSuccess(out var result) && result.Settings.WindowPlacement is { } saved)
        {
            var requested = new RectInt32(
                saved.X,
                saved.Y,
                Math.Max(saved.Width, minWidth),
                Math.Max(saved.Height, minHeight));
            var workArea = DisplayArea.GetFromRect(requested, DisplayAreaFallback.Nearest).WorkArea;
            var clamped = ClampRectToWorkArea(requested, workArea, minWidth, minHeight);

            AppWindow.MoveAndResize(clamped);
            _lastNormalBounds = clamped;
            if (saved.IsMaximized)
            {
                _presenter?.Maximize();
            }

            return;
        }

        var primaryWorkArea = DisplayArea.Primary.WorkArea;
        var defaultWidth = (int)Math.Ceiling(DefaultWindowWidthDip * scale);
        var defaultHeight = (int)Math.Ceiling(DefaultWindowHeightDip * scale);
        var clampedWidth = Math.Clamp(defaultWidth, Math.Min(minWidth, primaryWorkArea.Width), primaryWorkArea.Width);
        var clampedHeight = Math.Clamp(defaultHeight, Math.Min(minHeight, primaryWorkArea.Height), primaryWorkArea.Height);
        var centeredX = primaryWorkArea.X + Math.Max(0, (primaryWorkArea.Width - clampedWidth) / 2);
        var centeredY = primaryWorkArea.Y + Math.Max(0, (primaryWorkArea.Height - clampedHeight) / 2);
        var initialBounds = new RectInt32(centeredX, centeredY, clampedWidth, clampedHeight);

        AppWindow.MoveAndResize(initialBounds);
        _lastNormalBounds = initialBounds;
    }

    private static RectInt32 ClampRectToWorkArea(RectInt32 rect, RectInt32 workArea, int minWidth, int minHeight)
    {
        var width = Math.Clamp(rect.Width, Math.Min(minWidth, workArea.Width), workArea.Width);
        var height = Math.Clamp(rect.Height, Math.Min(minHeight, workArea.Height), workArea.Height);
        var x = Math.Clamp(rect.X, workArea.X, workArea.X + Math.Max(0, workArea.Width - width));
        var y = Math.Clamp(rect.Y, workArea.Y, workArea.Y + Math.Max(0, workArea.Height - height));
        return new RectInt32(x, y, width, height);
    }

    private double ResolveCurrentScale()
    {
        var xamlScale = RootLayout.XamlRoot?.RasterizationScale ?? 0.0;
        if (xamlScale > 0.0)
        {
            return Math.Max(xamlScale, 1.0);
        }

        return Math.Max(this.GetDpiForWindow() / 96.0, 1.0);
    }

    private void ApplyMinimumWindowSize(double scale)
    {
        if (_presenter is null || Math.Abs(scale - _lastAppliedScale) < 0.001)
        {
            return;
        }

        _lastAppliedScale = scale;
        _presenter.PreferredMinimumWidth = (int)Math.Ceiling(MinWindowWidthDip * scale);
        _presenter.PreferredMinimumHeight = (int)Math.Ceiling(MinWindowHeightDip * scale);
    }

    private void OnRootLayoutLoaded(object sender, RoutedEventArgs e)
    {
        RootLayout.Loaded -= OnRootLayoutLoaded;
        if (_unhooked || RootLayout.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        _trackedXamlRoot = xamlRoot;
        xamlRoot.Changed += OnXamlRootChanged;
        ApplyMinimumWindowSize(ResolveCurrentScale());
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        => ApplyMinimumWindowSize(ResolveCurrentScale());

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange)
        {
            return;
        }

        ApplyMinimumWindowSize(ResolveCurrentScale());

        if (_presenter is null || _presenter.State == OverlappedPresenterState.Restored)
        {
            _lastNormalBounds = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        args.Cancel = true;
        if (_isClosingDrainInProgress || _isCloseConfirmationOpen)
        {
            return;
        }

        var bounds = _lastNormalBounds ?? new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        var isMaximized = _presenter?.State == OverlappedPresenterState.Maximized;
        var placement = new WindowPlacementRecord(bounds.X, bounds.Y, bounds.Width, bounds.Height, isMaximized);
        _ = HandleCloseRequestAsync(placement);
    }

    private async Task HandleCloseRequestAsync(WindowPlacementRecord placement)
    {
        var hasActiveBlockingTask = ViewModel.TaskDrawer.HasActiveBlockingOperation;
        if (hasActiveBlockingTask)
        {
            if (_dialogService is DialogService hostDialogService)
            {
                hostDialogService.DismissActiveDialog();
            }

            _isCloseConfirmationOpen = true;
            bool confirmed;
            try
            {
                var title = _localizationService.GetStringOrFallback(
                    "Dialog_CloseActiveTask_Title",
                    "Operation in progress");
                var message = _localizationService.GetStringOrFallback(
                    "Dialog_CloseActiveTask_Message",
                    "An active install, uninstall, or write operation is still running. Cancel it and close WinRack anyway?");
                var primaryAction = _localizationService.GetStringOrFallback(
                    "Dialog_CloseActiveTask_PrimaryAction",
                    "Cancel task & close");
                var closeAction = _localizationService.GetStringOrFallback(
                    "Dialog_CloseActiveTask_CloseAction",
                    "Keep running");
                confirmed = await _dialogService.ShowConfirmationAsync(title, message, primaryAction, closeAction)
                    .ConfigureAwait(true);
            }
            finally
            {
                _isCloseConfirmationOpen = false;
            }

            if (!confirmed)
            {
                return;
            }
        }

        if (_isClosingDrainInProgress)
        {
            return;
        }

        _isClosingDrainInProgress = true;
        await DrainAndCloseAsync(placement).ConfigureAwait(true);
    }

    /// <summary>
    /// Immediately stops foreground watchers, drains bounded shutdown cleanup, and exits WinRack
    /// without an extra confirmation prompt after a detached P2 self-updater has been launched.
    /// </summary>
    internal void RequestGracefulExitForSelfUpdate()
    {
        if (_allowClose || _isClosingDrainInProgress)
        {
            return;
        }

        _isClosingDrainInProgress = true;
        var bounds = _lastNormalBounds ?? new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        var isMaximized = _presenter?.State == OverlappedPresenterState.Maximized;
        var placement = new WindowPlacementRecord(bounds.X, bounds.Y, bounds.Width, bounds.Height, isMaximized);
        _ = DrainAndCloseAsync(placement);
    }

    private async Task DrainAndCloseAsync(WindowPlacementRecord placement)
    {
        try
        {
            if (_dialogService is DialogService hostDialogService)
            {
                hostDialogService.DismissActiveDialog();
            }

            ContentFrame.Content = null;
            _watcherController.Stop();
            await SaveWindowPlacementBoundedAsync(placement).ConfigureAwait(true);

            try
            {
                await ViewModel.TaskDrawer.CancelAndWaitForShutdownAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Proceed with closure once the 300ms drain grace window elapses.
            }
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private async Task SaveWindowPlacementBoundedAsync(WindowPlacementRecord placement)
    {
        var saveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var saveTask = Task.Run(async () =>
        {
            try
            {
                await _settingsStore.SaveWindowPlacementAsync(placement, saveCts.Token).ConfigureAwait(false);
            }
            finally
            {
                saveCts.Dispose();
            }
        });

        _ = saveTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            await saveTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Abandon the bounded placement write cleanly so slow storage cannot stall window closure.
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
        => UnhookEvents();

    private void UnhookEvents()
    {
        if (_unhooked)
        {
            return;
        }

        _unhooked = true;
        RootLayout.Loaded -= OnRootLayoutLoaded;
        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }

        _navigationService.Navigated -= OnNavigationServiceNavigated;
        _scoopFileWatcher.ExternalChangeDetected -= OnScoopExternalChangeDetected;
        AppWindow.Changed -= OnAppWindowChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        Closed -= OnWindowClosed;
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_isSyncingNavigation)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            ViewModel.NavigateToCommand.Execute(AppPageKey.Settings);
            return;
        }

        if (args.SelectedItemContainer?.Tag is not string tag)
        {
            return;
        }

        var target = tag switch
        {
            "Overview" => AppPageKey.Overview,
            "Terminal" => AppPageKey.Terminal,
            "Apps" => AppPageKey.Apps,
            "Sdks" => AppPageKey.Sdks,
            "Run" => AppPageKey.Run,
            "AiCli" => AppPageKey.AiCli,
            _ => AppPageKey.Overview,
        };
        ViewModel.NavigateToCommand.Execute(target);
    }

    private void OnTitleBarPaneToggleRequested(Microsoft.UI.Xaml.Controls.TitleBar sender, object args)
        => ShellNavigationView.IsPaneOpen = !ShellNavigationView.IsPaneOpen;

    private void OnGlobalSearchButtonClick(object sender, RoutedEventArgs e)
        => _ = ShowGlobalSearchDialogAsync();

    private void OnGlobalSearchShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsOnboardingFullScreen)
        {
            return;
        }

        args.Handled = true;
        _ = ShowGlobalSearchDialogAsync();
    }

    private void OnConsoleShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsOnboardingFullScreen)
        {
            return;
        }

        args.Handled = true;
        ViewModel.ToggleTaskDrawerCommand.Execute(null);
    }

    private async Task ShowGlobalSearchDialogAsync()
    {
        if (_isGlobalSearchOpen || _allowClose || _isClosingDrainInProgress || Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        _isGlobalSearchOpen = true;
        try
        {
            using var scope = App.CurrentInstance.Services.CreateScope();
            var searchVm = scope.ServiceProvider.GetRequiredService<GlobalSearchViewModel>();
            if (_dialogService is DialogService hostDialogService)
            {
                _ = await hostDialogService.ShowContentDialogAsync(
                    () => new GlobalSearchDialog(searchVm)).ConfigureAwait(true);
            }
            else
            {
                var dialog = new GlobalSearchDialog(searchVm)
                {
                    XamlRoot = xamlRoot,
                    RequestedTheme = RootLayout.ActualTheme,
                };
                await dialog.ShowAsync().AsTask().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Ignore concurrent ContentDialog rejection cleanly if another modal is already active.
        }
        finally
        {
            _isGlobalSearchOpen = false;
        }
    }

    private void OnNavigationServiceNavigated(object? sender, AppNavigationEventArgs e)
    {
        var leftOnboarding = _wasOnOnboardingPage && e.PageKey != AppPageKey.Onboarding;
        _wasOnOnboardingPage = e.PageKey == AppPageKey.Onboarding;

        SyncNavigationSelection(e.PageKey);
        if (leftOnboarding && _isShellInitialized)
        {
            _ = RefreshScoopWatcherRootAsync();
        }

        if (e.PageKey == AppPageKey.Run &&
            _isShellInitialized &&
            !_isDrainingAddLaunchQueue &&
            _pendingAddLaunchTargets.Count > 0)
        {
            _ = DrainAddLaunchQueueAsync();
        }
    }

    private void SyncNavigationSelection(AppPageKey pageKey)
    {
        _isSyncingNavigation = true;
        try
        {
            if (pageKey == AppPageKey.Onboarding)
            {
                ShellNavigationView.SelectedItem = null;
                return;
            }

            if (pageKey == AppPageKey.Settings)
            {
                ShellNavigationView.SelectedItem = ShellNavigationView.SettingsItem;
                return;
            }

            var expectedTag = pageKey.ToString();
            var match = ShellNavigationView.MenuItems
                .OfType<NavigationViewItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, expectedTag, StringComparison.Ordinal));
            if (match is not null)
            {
                ShellNavigationView.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingNavigation = false;
        }
    }

    private void OnScoopExternalChangeDetected(object? sender, ScoopExternalChangeEventArgs e)
    {
        _ = e;
        if (_allowClose || _isClosingDrainInProgress)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_allowClose && !_isClosingDrainInProgress && ContentFrame.Content is IRefreshablePage refreshable)
            {
                _ = refreshable.RefreshAsync();
            }
        });
    }

    private bool HasOpenPopup()
        => RootLayout.XamlRoot is { } xamlRoot &&
           VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0;

    private void OnSearchShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsOnboardingFullScreen || _isGlobalSearchOpen || HasOpenPopup())
        {
            return;
        }

        if (ContentFrame.Content is ISearchablePage searchable)
        {
            args.Handled = true;
            searchable.FocusSearchBox();
        }
    }

    private void OnRefreshShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsOnboardingFullScreen || _isGlobalSearchOpen || HasOpenPopup())
        {
            return;
        }

        if (ContentFrame.Content is IRefreshablePage refreshable)
        {
            args.Handled = true;
            _ = refreshable.RefreshAsync();
        }
    }

    private void OnEscapeShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (HasOpenPopup())
        {
            return;
        }

        if (ViewModel.TaskDrawer.IsExpanded || ViewModel.HasCorruptSettingsWarning)
        {
            args.Handled = true;
            ViewModel.HandleEscapeKeyCommand.Execute(null);
        }
    }
}
