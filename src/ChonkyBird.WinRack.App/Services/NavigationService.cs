using ChonkyBird.WinRack.App.Views.Pages;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Maps domain-level <see cref="AppPageKey"/> routes onto WinUI 3 <see cref="Frame"/> pages
/// and forwards typed deep-link navigation parameters.
/// </summary>
public sealed partial class NavigationService : INavigationService
{
    private readonly ILogger<NavigationService>? _logger;
    private readonly GlobalExceptionRecorder? _exceptionRecorder;
    private Frame? _frame;

    /// <summary>
    /// Initializes a new instance of <see cref="NavigationService"/>.
    /// </summary>
    /// <param name="logger">Optional diagnostic logger for navigation telemetry.</param>
    /// <param name="exceptionRecorder">Optional recorder capturing unexpected page activation failures.</param>
    public NavigationService(
        ILogger<NavigationService>? logger = null,
        GlobalExceptionRecorder? exceptionRecorder = null)
    {
        _logger = logger;
        _exceptionRecorder = exceptionRecorder;
    }

    /// <inheritdoc />
    public AppPageKey CurrentPage { get; private set; } = AppPageKey.Overview;

    /// <inheritdoc />
    public object? CurrentParameter { get; private set; }

    /// <inheritdoc />
    public event EventHandler<AppNavigationEventArgs>? Navigated;

    /// <summary>
    /// Attaches the root shell content <see cref="Frame"/> used for top-level page transitions.
    /// </summary>
    /// <param name="frame">Root content frame.</param>
    public void Attach(Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frame = frame;
    }

    /// <inheritdoc />
    public bool NavigateTo(AppPageKey pageKey, object? parameter = null)
    {
        if (_frame is null)
        {
            return false;
        }

        var (pageType, effectiveParameter) = ResolveDestination(pageKey, parameter);
        if (_frame.Content?.GetType() == pageType)
        {
            if (_frame.Content is IDeepLinkTarget deepLinkTarget && effectiveParameter is not null)
            {
                deepLinkTarget.ApplyNavigationParameter(effectiveParameter);
            }

            CurrentPage = pageKey;
            CurrentParameter = effectiveParameter;
            Navigated?.Invoke(this, new AppNavigationEventArgs(pageKey, effectiveParameter));
            return true;
        }

        if (_logger is not null)
        {
            LogNavigating(_logger, pageKey, pageType.Name);
        }

        bool navigated;
        try
        {
            navigated = _frame.Navigate(pageType, effectiveParameter, new EntranceNavigationTransitionInfo());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            if (_logger is not null)
            {
                LogNavigationFailed(_logger, pageKey, pageType.Name, ex);
            }

            _exceptionRecorder?.RecordException(ex, $"NavigationService.NavigateTo({pageKey})");
            return false;
        }

        if (!navigated)
        {
            return false;
        }

        _frame.BackStack.Clear();
        CurrentPage = pageKey;
        CurrentParameter = effectiveParameter;
        Navigated?.Invoke(this, new AppNavigationEventArgs(pageKey, effectiveParameter));
        return true;
    }

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Information,
        Message = "Navigating to page {PageKey} ({PageTypeName}).")]
    private static partial void LogNavigating(ILogger logger, AppPageKey pageKey, string pageTypeName);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Error,
        Message = "Failed to navigate to page {PageKey} ({PageTypeName}).")]
    private static partial void LogNavigationFailed(ILogger logger, AppPageKey pageKey, string pageTypeName, Exception exception);

    private static (Type PageType, object? EffectiveParameter) ResolveDestination(AppPageKey pageKey, object? parameter)
        => pageKey switch
        {
            AppPageKey.Overview => (typeof(OverviewPage), parameter),
            AppPageKey.Terminal => (typeof(TerminalToolsPage), parameter),
            AppPageKey.Onboarding => (typeof(OnboardingPage), parameter),
            AppPageKey.Apps => (typeof(AppsPage), parameter),
            AppPageKey.Settings => (typeof(SettingsPage), parameter),
            AppPageKey.Run => (typeof(RunPage), parameter),
            AppPageKey.Sdks => (typeof(SdksPage), parameter),
            AppPageKey.AiCli => (typeof(AiCliPage), parameter),
            _ => (typeof(PlaceholderPage), parameter),
        };
}
