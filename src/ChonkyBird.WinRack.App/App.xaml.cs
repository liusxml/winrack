using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using XamlUnhandledExceptionEventArgs = Microsoft.UI.Xaml.UnhandledExceptionEventArgs;

namespace ChonkyBird.WinRack.App;

/// <summary>
/// Provides the WinUI 3 composition root, dependency injection container, global unhandled-exception
/// guards, and single-instance activation routing.
/// </summary>
public sealed partial class App : Application
{
    private readonly ServiceProvider _services;
    private readonly GlobalExceptionRecorder _exceptionRecorder;
    private readonly ILogger<App> _logger;
    private OnboardingWindow? _onboardingWindow;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="App"/> class.
    /// </summary>
    public App()
    {
        InitializeComponent();

        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection);
        _services = serviceCollection.BuildServiceProvider();
        _exceptionRecorder = _services.GetRequiredService<GlobalExceptionRecorder>();
        _logger = _services.GetRequiredService<ILogger<App>>();

        UnhandledException += OnXamlUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>
    /// Gets the active <see cref="App"/> instance.
    /// </summary>
    public static App CurrentInstance => (App)Current;

    /// <summary>
    /// Gets the application root service provider.
    /// </summary>
    public IServiceProvider Services => _services;

    /// <summary>
    /// Gets the active main window instance once launched.
    /// </summary>
    public MainWindow? MainWindow { get; private set; }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;

        _services.GetRequiredService<UiDispatcherService>().Attach(window.DispatcherQueue);
        _services.GetRequiredService<LogBatchDispatcher>().Attach(window.DispatcherQueue);
        _services.GetRequiredService<DialogService>().Attach(window);
        _services.GetRequiredService<FilePickerService>().Attach(window);

        var themeService = _services.GetRequiredService<ThemeService>();
        themeService.Attach(window);

        var initialSettingsResult = Program.InitialSettingsLoadResult
            ?? _services.GetRequiredService<WinRackSettingsStore>().LoadSync();
        var initialTheme = initialSettingsResult.TryGetSuccess(out var loaded)
            ? loaded.Settings.Theme
            : WinRackTheme.System;
        themeService.ApplyTheme(initialTheme);
        LogAppLaunched(_logger, initialTheme, initialSettingsResult.IsSuccess);

        window.Closed += OnMainWindowClosed;
        window.Activate();
        _ = InitializeMainWindowAsync(window, initialSettingsResult);
    }

    /// <summary>
    /// Brings the existing main window forward when activated from a secondary instance redirect,
    /// queueing any forwarded <c>--add-launch</c> target into the Run shortcut modal workflow.
    /// </summary>
    /// <param name="args">Forwarded activation arguments from <see cref="AppInstance"/>.</param>
    internal void HandleSecondaryActivation(AppActivationArguments args)
    {
        var window = MainWindow;
        if (_disposed || window is null)
        {
            return;
        }

        var pendingTarget = args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs
            && TryResolveAddLaunchTarget(launchArgs.Arguments, out var parsedTarget)
                ? parsedTarget
                : null;

        var dispatcher = _services.GetRequiredService<IUiDispatcher>();
        _ = dispatcher.EnqueueAsync(() =>
        {
            WinUIEx.WindowExtensions.Restore(window);
            WinUIEx.WindowExtensions.SetForegroundWindow(window);
            if (!string.IsNullOrWhiteSpace(pendingTarget))
            {
                window.EnqueueAddLaunchTarget(pendingTarget);
            }
        });
    }

    /// <summary>
    /// Opens the cold-start onboarding wizard window (or focuses an already open instance).
    /// </summary>
    internal void ShowOnboardingWindow()
    {
        if (_disposed)
        {
            return;
        }

        if (_onboardingWindow is { } existing)
        {
            WinUIEx.WindowExtensions.Restore(existing);
            WinUIEx.WindowExtensions.SetForegroundWindow(existing);
            return;
        }

        var onboarding = _services.GetRequiredService<OnboardingWindow>();
        _onboardingWindow = onboarding;
        _services.GetRequiredService<ThemeService>().ConfigureSecondaryWindow(onboarding);
        onboarding.Closed += OnOnboardingWindowClosed;
        onboarding.Activate();
    }

    private async Task InitializeMainWindowAsync(
        MainWindow window,
        WinRackResult<SettingsLoadResult>? initialSettingsResult)
    {
        await window.InitializeShellAsync(initialSettingsResult);
        if (_disposed || !ReferenceEquals(MainWindow, window))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(Program.InitialAddLaunchTarget))
        {
            window.EnqueueAddLaunchTarget(Program.InitialAddLaunchTarget);
            return;
        }

        if (initialSettingsResult is { } settingsResult &&
            settingsResult.TryGetSuccess(out var loaded) &&
            !loaded.Settings.HasCompletedOnboarding)
        {
            ShowOnboardingWindow();
        }
    }

    private void OnOnboardingWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is OnboardingWindow closedWindow)
        {
            closedWindow.Closed -= OnOnboardingWindowClosed;
            if (ReferenceEquals(_onboardingWindow, closedWindow))
            {
                _onboardingWindow = null;
            }
        }
    }

    private static bool TryResolveAddLaunchTarget(string? rawArguments, out string targetPath)
    {
        if (Core.Launcher.Interop.NativeShortcutFileService.TryExtractAddLaunchTarget(rawArguments, out var extracted))
        {
            var normalized = Core.Launcher.Interop.NativeShortcutFileService.NormalizeAddLaunchTarget(extracted);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                targetPath = normalized;
                return true;
            }
        }

        targetPath = string.Empty;
        return false;
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddWinRackCoreFoundation(ProcessRole.Gui, Environment.ProcessPath);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackCoreOrchestration();
        services.AddLogging(builder => builder.AddWinRackFileLogging(ProcessRole.Gui));

        services.TryAddSingleton<UiDispatcherService>();
        services.TryAddSingleton<IUiDispatcher>(sp => sp.GetRequiredService<UiDispatcherService>());

        services.TryAddSingleton<NavigationService>();
        services.TryAddSingleton<INavigationService>(sp => sp.GetRequiredService<NavigationService>());

        services.TryAddSingleton<FilePickerService>();
        services.TryAddSingleton<IFilePickerService>(sp => sp.GetRequiredService<FilePickerService>());

        services.TryAddSingleton<DialogService>();
        services.TryAddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogService>());

        services.TryAddSingleton<ClipboardService>();
        services.TryAddSingleton<IClipboardService>(sp => sp.GetRequiredService<ClipboardService>());

        services.TryAddSingleton<ShellLauncherService>();
        services.TryAddSingleton<IShellLauncher>(sp => sp.GetRequiredService<ShellLauncherService>());

        services.TryAddSingleton<WinUiLocalizationService>();
        services.TryAddSingleton<ILocalizationService>(sp => sp.GetRequiredService<WinUiLocalizationService>());

        services.TryAddSingleton<ThemeService>();
        services.TryAddSingleton<LogBatchDispatcher>();
        services.TryAddSingleton<ScoopWatcherController>();

        services.AddWinRackPresentation();
        services.TryAddSingleton<MainWindow>();
        services.TryAddTransient<OnboardingWindow>();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (MainWindow is not null)
        {
            MainWindow.Closed -= OnMainWindowClosed;
        }

        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LogAppClosing(_logger);
        if (_onboardingWindow is { } onboarding)
        {
            onboarding.Closed -= OnOnboardingWindowClosed;
            _onboardingWindow = null;
            onboarding.Close();
        }
        UnhandledException -= OnXamlUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        _services.GetService<ScoopFileWatcher>()?.Dispose();
        _services.Dispose();
    }

    private void OnXamlUnhandledException(object sender, XamlUnhandledExceptionEventArgs e)
        => _exceptionRecorder.RecordException(e.Exception, "Application.UnhandledException");

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            _exceptionRecorder.RecordException(exception, "AppDomain.UnhandledException");
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        => _exceptionRecorder.RecordException(e.Exception, "TaskScheduler.UnobservedTaskException");

    [LoggerMessage(
        EventId = 3101,
        Level = LogLevel.Information,
        Message = "WinRack GUI launched (theme={Theme}, settingsLoaded={SettingsLoaded}).")]
    private static partial void LogAppLaunched(ILogger logger, WinRackTheme theme, bool settingsLoaded);

    [LoggerMessage(
        EventId = 3102,
        Level = LogLevel.Information,
        Message = "WinRack main window closing; disposing host services.")]
    private static partial void LogAppClosing(ILogger logger);
}
