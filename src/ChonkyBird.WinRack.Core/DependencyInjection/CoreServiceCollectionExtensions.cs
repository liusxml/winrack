using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ChonkyBird.WinRack.Core.DependencyInjection;

/// <summary>
/// Registers all <c>Core.Foundation</c> services and role-partitioned rolling file logging into <see cref="IServiceCollection"/>.
/// </summary>
public static class CoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers WinRack <c>Core.Foundation</c> services scoped to <paramref name="processRole"/>.
    /// Interactive UAC HKLM rollback delegation (<see cref="IHklmRegistryRollbackHandler"/>) is registered only for <see cref="ProcessRole.Gui"/>.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <param name="processRole">Executing host role (<c>Gui</c>, <c>Cli</c>, or <c>Uac</c>).</param>
    /// <param name="workerExecutablePath">Optional explicit executable path for elevated worker launches.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddWinRackCoreFoundation(
        this IServiceCollection services,
        ProcessRole processRole,
        string? workerExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!Enum.IsDefined(processRole))
        {
            throw new ArgumentOutOfRangeException(nameof(processRole), processRole, "Unknown process role.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IWinRackPathProvider, WinRackPathProvider>();
        services.TryAddSingleton(AtomicFileWriter.Default);

        services.TryAddSingleton<ICrossProcessLockManager>(sp => new FileCrossProcessLockManager(
            sp.GetRequiredService<IWinRackPathProvider>(),
            processRole,
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IFreshEnvironmentProvider, Win32FreshEnvironmentProvider>();
        services.TryAddSingleton<IProcessRunner>(sp => new CliWrapProcessRunner(
            sp.GetRequiredService<IFreshEnvironmentProvider>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IElevatedWorkerLauncher, ShellExecuteElevatedWorkerLauncher>();
        services.TryAddSingleton<IElevatedActionExecutor>(sp => new WindowsElevatedActionExecutor(
            sp.GetRequiredService<IProcessRunner>()));

        services.TryAddSingleton<IElevationHelper>(sp => new ElevationHelper(
            sp.GetRequiredService<IElevatedWorkerLauncher>(),
            sp.GetRequiredService<TimeProvider>(),
            workerExecutablePath: workerExecutablePath));

        if (processRole == ProcessRole.Gui)
        {
            services.TryAddSingleton<IHklmRegistryRollbackHandler, ElevatedHklmRegistryRollbackHandler>();
        }

        services.TryAddSingleton<IChangeJournal>(sp => new FileChangeJournal(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<AtomicFileWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IHklmRegistryRollbackHandler>(),
            sp.GetRequiredService<ICrossProcessLockManager>()));

        services.TryAddSingleton<WinRackSettingsStore>(sp => new WinRackSettingsStore(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetRequiredService<AtomicFileWriter>(),
            sp.GetRequiredService<IChangeJournal>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IAuditLogWriter>(sp => new JsonlAuditLogWriter(
            sp.GetRequiredService<IWinRackPathProvider>(),
            processRole,
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(sp => new GlobalExceptionRecorder(
            sp.GetRequiredService<IWinRackPathProvider>(),
            processRole,
            sp.GetRequiredService<TimeProvider>(),
            fallbackErrorWriter: Console.Error));

        services.TryAddSingleton<IManualUpdateChecker>(sp => new GitHubReleaseUpdateChecker(
            timeProvider: sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    /// <summary>
    /// Adds WinRack's role-partitioned, secret-redacted rolling file logger provider to <paramref name="builder"/>.
    /// </summary>
    /// <param name="builder">Logging builder.</param>
    /// <param name="processRole">Executing host role determining log file naming (<c>winrack-&lt;role&gt;-yyyyMMdd.log</c>).</param>
    /// <param name="minLevel">Minimum log level written to disk.</param>
    /// <returns>The updated <see cref="ILoggingBuilder"/>.</returns>
    public static ILoggingBuilder AddWinRackFileLogging(
        this ILoggingBuilder builder,
        ProcessRole processRole,
        LogLevel minLevel = LogLevel.Information)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!Enum.IsDefined(processRole))
        {
            throw new ArgumentOutOfRangeException(nameof(processRole), processRole, "Unknown process role.");
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IWinRackPathProvider, WinRackPathProvider>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, PerRoleRollingFileLoggerProvider>(sp =>
            new PerRoleRollingFileLoggerProvider(
                sp.GetRequiredService<IWinRackPathProvider>(),
                processRole,
                sp.GetRequiredService<TimeProvider>(),
                minLevel)));

        return builder;
    }
}
