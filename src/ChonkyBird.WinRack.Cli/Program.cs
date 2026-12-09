using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Cli.Commands;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.Extensions.DependencyInjection;

namespace ChonkyBird.WinRack.Cli;

/// <summary>
/// Entry point for the WinRack synchronous command-line interface.
/// </summary>
public static class Program
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Main CLI entry point: configures BOM-free UTF-8 I/O, Ctrl+C cancellation, startup culture loading,
    /// and top-level unhandled exception/JSON fallback handling.
    /// </summary>
    /// <param name="args">Command-line arguments passed by the operating system.</param>
    /// <returns>Process exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        ConfigureConsoleUtf8NoBom();

        using var shutdownCts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            try
            {
                shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Shutdown cancellation source is already disposed during exit.
            }
        };

        Console.CancelKeyPress += cancelHandler;
        try
        {
            return await RunAsync(
                args,
                Console.Out,
                Console.Error,
                applyThreadCulture: true,
                cancellationToken: shutdownCts.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    /// <summary>
    /// Executes a complete CLI host lifecycle against explicit output writers for testability.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="standardOutput">Destination writer for standard output.</param>
    /// <param name="standardError">Destination writer for standard error.</param>
    /// <param name="serviceProvider">Optional prebuilt DI service provider; builds a default provider when <see langword="null"/>.</param>
    /// <param name="applyThreadCulture">Whether to assign process/thread UI cultures and attach AppDomain/TaskScheduler crash hooks.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Process exit code.</returns>
    public static async Task<int> RunAsync(
        string[]? args,
        TextWriter standardOutput,
        TextWriter standardError,
        IServiceProvider? serviceProvider = null,
        bool applyThreadCulture = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);

        ServiceProvider? ownedProvider = null;
        GlobalExceptionRecorder? recorder = null;
        var jsonRequested = CliCommandRouter.HasJsonFlag(args);
        var resolvedCulture = CultureInfo.CurrentUICulture;

        UnhandledExceptionEventHandler? domainHandler = null;
        EventHandler<UnobservedTaskExceptionEventArgs>? taskHandler = null;

        try
        {
            IServiceProvider activeProvider;
            if (serviceProvider is not null)
            {
                activeProvider = serviceProvider;
            }
            else
            {
                ownedProvider = BuildDefaultServiceProvider(standardOutput, standardError, () => resolvedCulture);
                activeProvider = ownedProvider;
            }

            var pathProvider = activeProvider.GetRequiredService<IWinRackPathProvider>();
            recorder = activeProvider.GetRequiredService<GlobalExceptionRecorder>();

            if (applyThreadCulture)
            {
                domainHandler = (_, eventArgs) =>
                {
                    if (eventArgs.ExceptionObject is Exception unhandled)
                    {
                        recorder.RecordException(unhandled, "Cli.AppDomain.UnhandledException");
                    }
                };
                taskHandler = (_, eventArgs) =>
                {
                    eventArgs.SetObserved();
                    recorder.RecordException(eventArgs.Exception, "Cli.TaskScheduler.UnobservedTaskException");
                };

                AppDomain.CurrentDomain.UnhandledException += domainHandler;
                TaskScheduler.UnobservedTaskException += taskHandler;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!CliCommandRouter.IsMetadataVersionInvocation(args))
            {
                resolvedCulture = ApplyStartupCulture(pathProvider, applyThreadCulture);
            }

            var router = activeProvider.GetRequiredService<CliCommandRouter>();
            return await router.ExecuteAsync(args, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelledMsg = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.Cancelled, resolvedCulture);
            await CliCommandRouter.WriteErrorAsync(
                standardOutput,
                standardError,
                jsonRequested,
                ExtractCommandToken(args),
                WinRackErrorCode.Cancelled,
                cancelledMsg,
                resolvedCulture).ConfigureAwait(false);
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            var activeRecorder = recorder ?? new GlobalExceptionRecorder(
                new WinRackPathProvider(),
                ProcessRole.Cli,
                fallbackErrorWriter: standardError);
            activeRecorder.RecordException(ex, "Cli.Host.UnhandledException");

            var message = CoreErrorMessageProvider.FormatFailure(
                new WinRackFailure(WinRackErrorCode.GeneralError, SensitiveDataRedactor.Redact(ex.Message)),
                resolvedCulture);
            await CliCommandRouter.WriteErrorAsync(
                standardOutput,
                standardError,
                jsonRequested,
                ExtractCommandToken(args),
                WinRackErrorCode.GeneralError,
                message,
                resolvedCulture).ConfigureAwait(false);
            return CliExitCodes.GeneralFailure;
        }
        finally
        {
            if (domainHandler is not null)
            {
                AppDomain.CurrentDomain.UnhandledException -= domainHandler;
            }

            if (taskHandler is not null)
            {
                TaskScheduler.UnobservedTaskException -= taskHandler;
            }

            if (ownedProvider is not null)
            {
                await ownedProvider.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void ConfigureConsoleUtf8NoBom()
    {
        try
        {
            Console.OutputEncoding = s_utf8NoBom;
        }
        catch (IOException)
        {
            // Ignore when no console handle is attached to stdout.
        }

        try
        {
            Console.InputEncoding = s_utf8NoBom;
        }
        catch (IOException)
        {
            // Ignore when no console handle is attached to stdin.
        }
    }

    private static ServiceProvider BuildDefaultServiceProvider(
        TextWriter standardOutput,
        TextWriter standardError,
        Func<CultureInfo> cultureProvider)
    {
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Cli, Environment.ProcessPath);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackCoreOrchestration();

        services.AddSingleton<ICliCommand>(sp => new EnvCheckCommand(sp.GetRequiredService<IWinRackPathProvider>()));
        services.AddSingleton<ICliCommand, SummaryCommand>();
        services.AddSingleton<ICliCommand, FindCommand>();
        services.AddSingleton<ICliCommand>(sp => new DoctorCommand(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<Core.Scoop.Checkup.ICheckupEngine>(),
            sp.GetRequiredService<Core.Orchestration.Diagnostics.IPathConflictAnalyzer>(),
            sp.GetRequiredService<Core.Launcher.Services.IShortcutCatalogService>(),
            sp.GetRequiredService<Core.Orchestration.Diagnostics.ISupportBundleExporter>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICliCommand, LaunchCommand>();
        services.AddSingleton<ICliCommand, AppCommand>();
        services.AddSingleton<ICliCommand, SdkCommand>();
        services.AddSingleton<ICliCommand, RunCommand>();
        services.AddSingleton<ICliCommand, JournalCommand>();

        services.AddSingleton(sp => new CliCommandRouter(
            sp.GetServices<ICliCommand>(),
            sp.GetRequiredService<GlobalExceptionRecorder>(),
            standardOutput,
            standardError,
            cultureProvider));

        return services.BuildServiceProvider();
    }

    private static CultureInfo ApplyStartupCulture(IWinRackPathProvider pathProvider, bool applyToCurrentThread)
    {
        var settingsResult = EnvCheckCommand.InspectSettingsReadOnly(pathProvider.SettingsFilePath);
        var culture = settingsResult.Settings.Language.ResolveCulture();

        if (applyToCurrentThread)
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }

        return culture;
    }

    private static string ExtractCommandToken(string[]? args)
        => args?.FirstOrDefault(static arg => !string.Equals(arg, "--json", StringComparison.Ordinal)) ?? string.Empty;
}
