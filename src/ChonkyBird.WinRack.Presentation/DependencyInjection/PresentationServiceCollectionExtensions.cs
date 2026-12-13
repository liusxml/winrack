using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.AiCli;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChonkyBird.WinRack.Presentation.DependencyInjection;

/// <summary>
/// Registers UI-agnostic WinRack Presentation localization helpers and Shell/Apps/Settings ViewModels.
/// </summary>
public static class PresentationServiceCollectionExtensions
{
    /// <summary>
    /// Adds Presentation localizers and ViewModels directly into <paramref name="services"/>.
    /// Host UI applications must also register platform implementations of
    /// <c>ILocalizationService</c>, <c>INavigationService</c>, <c>IDialogService</c>,
    /// <c>IUiDispatcher</c>, <c>IClipboardService</c>, <c>IFilePickerService</c>, and <c>IShellLauncher</c>.
    /// </summary>
    /// <param name="services">Target dependency injection container.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddWinRackPresentation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ErrorCodeLocalizer>();
        services.TryAddSingleton<PageFilterStateStore>();
        services.TryAddSingleton<TaskDrawerViewModel>();
        services.TryAddSingleton<MainShellViewModel>();
        services.TryAddTransient<GlobalSearchViewModel>();
        services.TryAddTransient<OverviewViewModel>();
        services.TryAddTransient<TerminalToolsViewModel>();

        services.TryAddTransient<AppsInstalledViewModel>();
        services.TryAddTransient<AppsExploreViewModel>();
        services.TryAddTransient<AppsBucketsViewModel>();
        services.TryAddTransient<AppsMaintenanceViewModel>();
        services.TryAddTransient<RunViewModel>();
        services.TryAddTransient<SdksOverviewViewModel>();
        services.TryAddTransient<SdkPluginsAndVersionsViewModel>();
        services.TryAddTransient<VfoxSettingsViewModel>();
        services.TryAddTransient<OnboardingViewModel>();
        services.TryAddTransient<AiCliViewModel>();
        services.TryAddTransient<SettingsViewModel>();

        return services;
    }
}
