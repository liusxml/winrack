using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Launching;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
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
        services.TryAddSingleton(new RegisteredProcessRole(processRole));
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
    /// Registers all <c>Core.Scoop</c> path resolution, scanning, execution, configuration,
    /// and Checkup engine services (requires <see cref="AddWinRackCoreFoundation"/>).
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddWinRackCoreScoop(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IScoopPathResolver>(_ => new ScoopPathResolver());
        services.TryAddSingleton(sp => new CatalogIndexStore(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<AtomicFileWriter>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IScoopScanner>(sp => new ScoopScanner(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<CatalogIndexStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<ScoopScanner>>()));
        services.TryAddSingleton(sp => new ScoopWorkspaceStore(
            sp.GetRequiredService<IScoopScanner>()));
        services.TryAddSingleton(sp => new ScoopFileWatcher(
            timeProvider: sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IScoopCommandExecutor>(sp => new ScoopPowerShellAdapter(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetService<ScoopFileWatcher>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(sp => new ScoopConfigStore(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetRequiredService<AtomicFileWriter>(),
            sp.GetService<IChangeJournal>(),
            sp.GetService<ScoopFileWatcher>()));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineAria2Rule>(sp =>
            new BaselineAria2Rule(
                sp.GetRequiredService<IScoopCommandExecutor>(),
                sp.GetRequiredService<ScoopConfigStore>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineExtractToolsRule>(sp =>
            new BaselineExtractToolsRule(
                sp.GetRequiredService<IScoopCommandExecutor>(),
                sp.GetRequiredService<ScoopConfigStore>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineScoopPolishRule>(sp =>
            new BaselineScoopPolishRule(
                sp.GetRequiredService<ScoopConfigStore>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineExtrasBucketRule>(sp =>
            new BaselineExtrasBucketRule(
                sp.GetRequiredService<IScoopCommandExecutor>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineLongPathsRule>(sp =>
            new BaselineLongPathsRule(
                sp.GetRequiredService<IElevationHelper>(),
                sp.GetService<IChangeJournal>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, BaselineDeveloperModeRule>(sp =>
            new BaselineDeveloperModeRule(
                sp.GetRequiredService<IElevationHelper>(),
                sp.GetService<IChangeJournal>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, CoreToolsRule>(_ => new CoreToolsRule()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, DiskHealthRule>(_ => new DiskHealthRule()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, PowerShellVersionRule>(sp =>
            new PowerShellVersionRule(sp.GetRequiredService<IProcessRunner>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICheckupRule, WindowsTerminalRule>(_ => new WindowsTerminalRule()));

        services.TryAddSingleton<ICheckupEngine>(sp => new CheckupEngine(
            sp.GetServices<ICheckupRule>(),
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<IScoopScanner>(),
            sp.GetRequiredService<ScoopConfigStore>(),
            sp.GetRequiredService<WinRackSettingsStore>(),
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetService<IScoopCommandExecutor>(),
            sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    /// <summary>
    /// Registers all <c>Core.Launcher</c> COM shortcut, user PATH, classic Explorer context menu,
    /// alias collision, catalog, and reconciler services (requires <see cref="AddWinRackCoreFoundation"/>).
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddWinRackCoreLauncher(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(sp => new NativeShortcutFileService(
            sp.GetRequiredService<AtomicFileWriter>()));

        services.TryAddSingleton<IUserPathRegistrar>(sp => new UserPathRegistrar(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetService<IChangeJournal>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IContextMenuRegistrar>(sp => new ClassicContextMenuRegistrar(
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetService<IChangeJournal>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(sp => new AliasCollisionDetector(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetService<IFreshEnvironmentProvider>()));

        services.TryAddSingleton(sp => new ShortcutCatalogService(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetRequiredService<NativeShortcutFileService>(),
            sp.GetRequiredService<AliasCollisionDetector>(),
            sp.GetRequiredService<AtomicFileWriter>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IShortcutCatalogService>(sp =>
            sp.GetRequiredService<ShortcutCatalogService>());

        services.TryAddSingleton(sp => new ShortcutReconciler(
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetRequiredService<ShortcutCatalogService>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    /// <summary>
    /// Registers WinRack <c>Core.Vfox</c> SDK management, <c>config.yaml</c> persistence,
    /// <c>.vfox.toml</c> generation, and read-only shell hook snippet services into <paramref name="services"/>.
    /// </summary>
    /// <param name="services">Target dependency injection service collection.</param>
    /// <returns>The updated <paramref name="services"/> collection for chaining.</returns>
    public static IServiceCollection AddWinRackCoreVfox(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IVfoxPathResolver>(sp => new VfoxPathResolver(
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetService<IFreshEnvironmentProvider>()));

        services.TryAddSingleton(sp => new VfoxCommandRunner(
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetService<WinRackSettingsStore>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            logger: sp.GetService<ILogger<VfoxCommandRunner>>()));

        services.TryAddSingleton<IVfoxService>(sp => new VfoxService(
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<VfoxCommandRunner>(),
            sp.GetService<WinRackSettingsStore>(),
            changeJournal: sp.GetService<IChangeJournal>()));

        services.TryAddSingleton(sp => new VfoxConfigStore(
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<VfoxCommandRunner>(),
            sp.GetRequiredService<ICrossProcessLockManager>(),
            sp.GetService<AtomicFileWriter>(),
            sp.GetService<WinRackSettingsStore>(),
            sp.GetService<IChangeJournal>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(sp => new VfoxTomlGenerator(
            sp.GetRequiredService<IVfoxService>(),
            sp.GetService<AtomicFileWriter>(),
            sp.GetService<ICrossProcessLockManager>(),
            sp.GetService<WinRackSettingsStore>()));
        services.TryAddSingleton<IVfoxTomlGenerator>(sp => sp.GetRequiredService<VfoxTomlGenerator>());

        services.TryAddSingleton<ShellHookSnippetProvider>();

        return services;
    }

    /// <summary>
    /// Registers WinRack <c>Core.Orchestration</c> cross-domain services including headless policy enforcement,
    /// <c>PATH</c> shadow conflict analysis, support bundle export, cold-start onboarding bootstrap,
    /// and fresh-environment shortcut launching.
    /// </summary>
    /// <param name="services">Target dependency injection service collection.</param>
    /// <returns>The updated <see cref="IServiceCollection"/> collection for chaining.</returns>
    public static IServiceCollection AddWinRackCoreOrchestration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(_ => new HeadlessPolicyGuard());

        services.TryAddSingleton<IPathConflictAnalyzer>(sp => new PathConflictAnalyzer(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<IFreshEnvironmentProvider>(),
            sp.GetService<IVfoxService>(),
            sp.GetService<WinRackSettingsStore>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<ISupportBundleExporter>(sp => new SupportBundleExporter(
            sp.GetRequiredService<IWinRackPathProvider>(),
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<ICheckupEngine>(),
            sp.GetRequiredService<IPathConflictAnalyzer>(),
            sp.GetRequiredService<IShortcutCatalogService>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetService<WinRackSettingsStore>(),
            sp.GetService<IScoopScanner>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IBootstrapOrchestrator>(sp => new BootstrapOrchestrator(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<IScoopCommandExecutor>(),
            sp.GetRequiredService<ICheckupEngine>(),
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<WinRackSettingsStore>(),
            sp.GetRequiredService<TimeProvider>(),
            lockManager: sp.GetRequiredService<ICrossProcessLockManager>(),
            dependencies: new BootstrapOrchestratorDependencies(
                VfoxConfigStore: sp.GetService<VfoxConfigStore>(),
                UnifiedProxyService: sp.GetService<IUnifiedProxyService>(),
                UserPathRegistrar: sp.GetService<IUserPathRegistrar>(),
                ContextMenuRegistrar: sp.GetService<IContextMenuRegistrar>(),
                TerminalInfraInspector: sp.GetService<ITerminalInfraInspector>(),
                ManagedProfileWriter: sp.GetService<IManagedProfileWriter>())));

        services.TryAddSingleton<IFreshEnvironmentLauncher>(sp => new FreshEnvironmentLauncher(
            sp.GetRequiredService<IShortcutCatalogService>(),
            sp.GetRequiredService<IFreshEnvironmentProvider>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ICrossProcessLockManager>()?.ProcessRole ?? ProcessRole.Cli));

        services.TryAddSingleton<IUnifiedProxyService>(sp => new UnifiedProxyService(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetRequiredService<ScoopConfigStore>(),
            sp.GetRequiredService<IVfoxPathResolver>(),
            sp.GetRequiredService<VfoxConfigStore>(),
            sp.GetService<WinRackSettingsStore>(),
            sp.GetService<IAuditLogWriter>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ICrossProcessLockManager>()?.ProcessRole ?? ProcessRole.Gui));

        services.TryAddSingleton<IRunningAppProcessInspector>(sp => new RunningAppProcessInspector(
            sp.GetRequiredService<IScoopPathResolver>(),
            sp.GetService<WinRackSettingsStore>()));

        if (ResolveRegisteredProcessRole(services) == ProcessRole.Gui)
        {
            services.TryAddSingleton<ITerminalInfraInspector>(sp => new TerminalInfraInspector(
                sp.GetRequiredService<IScoopPathResolver>(),
                sp.GetRequiredService<IScoopScanner>(),
                sp.GetRequiredService<IScoopCommandExecutor>(),
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetService<WinRackSettingsStore>(),
                sp.GetService<IChangeJournal>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>()));

            services.TryAddSingleton<IManagedProfileWriter>(sp => new ManagedProfileWriter(
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<AtomicFileWriter>(),
                sp.GetService<IChangeJournal>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>()));

            services.TryAddSingleton<IStarshipPresetApplier>(sp => new StarshipPresetApplier(
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<AtomicFileWriter>(),
                sp.GetService<IChangeJournal>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>()));

            services.TryAddSingleton<IAppUpdateCoordinator>(sp => new AppUpdateCoordinator(
                sp.GetRequiredService<IRunningAppProcessInspector>(),
                sp.GetRequiredService<IScoopPathResolver>(),
                sp.GetRequiredService<IScoopCommandExecutor>(),
                sp.GetRequiredService<IFreshEnvironmentProvider>(),
                sp.GetService<WinRackSettingsStore>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>()));

            services.TryAddSingleton<IDetachedSelfUpdateLauncher>(sp => new DetachedSelfUpdateLauncher(
                sp.GetRequiredService<IScoopPathResolver>(),
                sp.GetService<WinRackSettingsStore>(),
                sp.GetRequiredService<AtomicFileWriter>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>()));
        }

        return services;
    }

    private static ProcessRole? ResolveRegisteredProcessRole(IServiceCollection services)
        => services
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<RegisteredProcessRole>()
            .Select(static marker => (ProcessRole?)marker.Role)
            .FirstOrDefault();

    private sealed record RegisteredProcessRole(ProcessRole Role);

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
