using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Pages;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinUIEx;

namespace ChonkyBird.WinRack.App.Views.Windows;

/// <summary>
/// Primary desktop shell window hosting navigation, keyboard shortcuts, Scoop monitoring, and the task drawer.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const double MinWindowWidthDip = 960.0;
    private const double MinWindowHeightDip = 640.0;
    private const double DefaultWindowWidthDip = 1200.0;
    private const double DefaultWindowHeightDip = 760.0;

    private readonly NavigationService _navigationService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly ScoopFileWatcher _scoopFileWatcher;

    private OverlappedPresenter? _presenter;
    private RectInt32? _lastNormalBounds;
    private bool _isSyncingNavigation;
    private bool _isClosingDrainInProgress;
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
    public MainWindow(
        MainShellViewModel viewModel,
        NavigationService navigationService,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        ScoopFileWatcher scoopFileWatcher)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(navigationService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopFileWatcher);

        ViewModel = viewModel;
        _navigationService = navigationService;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _scoopFileWatcher = scoopFileWatcher;

        InitializeComponent();
        Title = "WinRack";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppIconService.ApplyWindowIcon(this);

        _navigationService.Attach(ContentFrame);
        _navigationService.Navigated += OnNavigationServiceNavigated;
        _scoopFileWatcher.ExternalChangeDetected += OnScoopExternalChangeDetected;

        ConfigureWindowPlacement();
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// Gets the root shell ViewModel.
    /// </summary>
    public MainShellViewModel ViewModel { get; }

    /// <summary>
    /// Initializes the shell ViewModel, selects the initial destination, and starts Scoop monitoring.
    /// </summary>
    /// <returns>A task representing asynchronous shell initialization.</returns>
    public async Task InitializeShellAsync()
    {
        await ViewModel.InitializeAsync().ConfigureAwait(true);
        if (_allowClose || _isClosingDrainInProgress)
        {
            return;
        }

        if (ContentFrame.Content is null)
        {
            ViewModel.NavigateToCommand.Execute(AppPageKey.Apps);
        }
        else
        {
            SyncNavigationSelection(ViewModel.SelectedPage);
        }

        var roots = await Task.Run(async () =>
        {
            var loaded = await _settingsStore.LoadAsync().ConfigureAwait(false);
            var settings = loaded.TryGetSuccess(out var result) ? result.Settings : null;
            return _scoopPathResolver.Resolve(settings);
        }).ConfigureAwait(true);

        if (!_allowClose &&
            !_isClosingDrainInProgress &&
            roots.TryGetSuccess(out var resolved) &&
            resolved.UserRootExists &&
            !string.IsNullOrWhiteSpace(resolved.UserRoot))
        {
            _scoopFileWatcher.Start(resolved.UserRoot);
        }
    }

    private void ConfigureWindowPlacement()
    {
        _presenter = AppWindow.Presenter as OverlappedPresenter;
        var scale = Math.Max(this.GetDpiForWindow() / 96.0, 1.0);
        var minWidth = (int)Math.Ceiling(MinWindowWidthDip * scale);
        var minHeight = (int)Math.Ceiling(MinWindowHeightDip * scale);

        if (_presenter is not null)
        {
            _presenter.PreferredMinimumWidth = minWidth;
            _presenter.PreferredMinimumHeight = minHeight;
        }

        var loaded = _settingsStore.LoadSync();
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

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange)
        {
            return;
        }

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
        if (_isClosingDrainInProgress)
        {
            return;
        }

        _isClosingDrainInProgress = true;
        var bounds = _lastNormalBounds ?? new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        var isMaximized = _presenter?.State == OverlappedPresenterState.Maximized;
        var placement = new WindowPlacementRecord(bounds.X, bounds.Y, bounds.Width, bounds.Height, isMaximized);
        _ = DrainAndCloseAsync(placement);
    }

    private async Task DrainAndCloseAsync(WindowPlacementRecord placement)
    {
        try
        {
            ContentFrame.Content = null;
            _scoopFileWatcher.Stop();

            using var saveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try
            {
                await Task.Run(
                    async () => await _settingsStore.SaveWindowPlacementAsync(placement, saveCts.Token).ConfigureAwait(false),
                    saveCts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Window closure must never hang beyond the shutdown budget.
            }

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

    private void OnWindowClosed(object sender, WindowEventArgs args)
        => UnhookEvents();

    private void UnhookEvents()
    {
        if (_unhooked)
        {
            return;
        }

        _unhooked = true;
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
            "Apps" => AppPageKey.Apps,
            "Sdks" => AppPageKey.Sdks,
            "Run" => AppPageKey.Run,
            "AiCli" => AppPageKey.AiCli,
            _ => AppPageKey.Apps,
        };
        ViewModel.NavigateToCommand.Execute(target);
    }

    private void OnNavigationServiceNavigated(object? sender, AppNavigationEventArgs e)
        => SyncNavigationSelection(e.PageKey);

    private void SyncNavigationSelection(AppPageKey pageKey)
    {
        _isSyncingNavigation = true;
        try
        {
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

    private void OnSearchShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        (ContentFrame.Content as ISearchablePage)?.FocusSearchBox();
    }

    private void OnRefreshShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ContentFrame.Content is IRefreshablePage refreshable)
        {
            _ = refreshable.RefreshAsync();
        }
    }

    private void OnEscapeShortcutInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.TaskDrawer.IsExpanded || ViewModel.HasCorruptSettingsWarning)
        {
            args.Handled = true;
            ViewModel.HandleEscapeKeyCommand.Execute(null);
        }
    }
}
