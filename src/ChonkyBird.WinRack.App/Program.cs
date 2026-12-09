using System.Globalization;
using System.Runtime.InteropServices;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.Globalization;
using WinRT;

namespace ChonkyBird.WinRack.App;

/// <summary>
/// Entry point for the WinRack desktop workbench, single-instance activation redirector,
/// and elevated UAC worker host.
/// </summary>
public static class Program
{
    private const string SingleInstanceKey = "ChonkyBird.WinRack.Main";

    /// <summary>
    /// Gets the initial file/folder path supplied via <c>--add-launch</c> during process startup, if any.
    /// </summary>
    internal static string? InitialAddLaunchTarget { get; private set; }

    /// <summary>
    /// Gets the initial settings load result captured prior to WinUI startup so corrupt-settings recovery metadata is preserved.
    /// </summary>
    internal static WinRackResult<SettingsLoadResult>? InitialSettingsLoadResult { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        if (ElevationHelper.IsElevatedWorkerInvocation(args))
        {
            return RunElevatedWorkerEntryPoint(args);
        }

        InitialAddLaunchTarget = ResolveInitialAddLaunchTarget(args);
        ComWrappersSupport.InitializeComWrappers();
        ApplyStartupCultureOverride();

        var mainInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);
        if (!mainInstance.IsCurrent)
        {
            var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Offload WinRT redirection off the STA thread to prevent deadlock during launch.
            Task.Run(async () => await mainInstance.RedirectActivationToAsync(activationArgs).AsTask().ConfigureAwait(false))
                .GetAwaiter()
                .GetResult();
            return 0;
        }

        mainInstance.Activated += OnSecondaryInstanceActivated;
        try
        {
            Application.Start(static _ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                var app = new App();
                GC.KeepAlive(app);
            });
        }
        finally
        {
            mainInstance.Activated -= OnSecondaryInstanceActivated;
            mainInstance.UnregisterKey();
        }

        return 0;
    }

    private static int RunElevatedWorkerEntryPoint(string[] args)
    {
        var pathProvider = new WinRackPathProvider();
        var recorder = new GlobalExceptionRecorder(pathProvider, ProcessRole.Uac);

        try
        {
            return ElevationHelper.RunElevatedWorkerHost(args, exceptionRecorder: recorder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            recorder.RecordException(ex, "Program.RunElevatedWorkerEntryPoint");
            return 1;
        }
        finally
        {
            TryDeleteTokenFileFromArgs(args);
        }
    }

    private static void TryDeleteTokenFileFromArgs(string[]? args)
    {
        if (!ElevationHelper.TryParseElevatedWorkerArguments(args, out _, out _, out var tokenFilePath))
        {
            return;
        }

        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var expectedTokenDir = string.IsNullOrWhiteSpace(localAppData)
                ? Path.GetTempPath()
                : Path.Combine(localAppData, "Temp");
            if (!string.IsNullOrWhiteSpace(expectedTokenDir))
            {
                ElevatedPipeProtocol.TryDeleteTokenFile(tokenFilePath, expectedTokenDir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Token cleanup is best-effort after RunElevatedWorkerHost has already completed or faulted.
        }
    }

    private static string? ResolveInitialAddLaunchTarget(string[]? args)
    {
        if (Core.Launcher.Interop.NativeShortcutFileService.TryExtractAddLaunchTarget(
                Environment.CommandLine,
                out var rawCommandLineTarget))
        {
            var normalizedCommandLineTarget =
                Core.Launcher.Interop.NativeShortcutFileService.NormalizeAddLaunchTarget(rawCommandLineTarget);
            if (!string.IsNullOrWhiteSpace(normalizedCommandLineTarget))
            {
                return normalizedCommandLineTarget;
            }
        }

        var fallbackArg = ParseAddLaunchArgument(args);
        if (string.IsNullOrWhiteSpace(fallbackArg))
        {
            return null;
        }

        var normalizedFallback =
            Core.Launcher.Interop.NativeShortcutFileService.NormalizeAddLaunchTarget(fallbackArg);
        return string.IsNullOrWhiteSpace(normalizedFallback) ? null : normalizedFallback;
    }

    private static string? ParseAddLaunchArgument(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--add-launch", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1].Trim();
            }
        }

        return null;
    }

    private static void ApplyStartupCultureOverride()
    {
        var language = WinRackLanguage.System;
        try
        {
            var paths = new WinRackPathProvider();
            var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui);
            var settingsStore = new WinRackSettingsStore(paths, lockManager);
            var loaded = settingsStore.LoadSync();
            InitialSettingsLoadResult = loaded;
            if (loaded.TryGetSuccess(out var result))
            {
                language = result.Settings.Language;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            language = WinRackLanguage.System;
        }

        var culture = language.ResolveCulture();
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;

        try
        {
            ApplicationLanguages.PrimaryLanguageOverride = culture.Name;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UnauthorizedAccessException or COMException)
        {
            // Unpackaged runs or stripped MUI test hosts retain thread CultureInfo fallback gracefully.
        }
    }

    private static void OnSecondaryInstanceActivated(object? sender, AppActivationArguments args)
    {
        if (Application.Current is App app)
        {
            app.HandleSecondaryActivation(args);
        }
    }
}
