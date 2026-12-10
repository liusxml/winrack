using ChonkyBird.WinRack.App.Views.Pages;
using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Maps domain-level <see cref="AppPageKey"/> routes onto WinUI 3 <see cref="Frame"/> pages
/// and forwards typed deep-link navigation parameters.
/// </summary>
public sealed class NavigationService : INavigationService
{
    private Frame? _frame;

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

        var navigated = _frame.Navigate(pageType, effectiveParameter);
        if (!navigated)
        {
            return false;
        }

        CurrentPage = pageKey;
        CurrentParameter = effectiveParameter;
        Navigated?.Invoke(this, new AppNavigationEventArgs(pageKey, effectiveParameter));
        return true;
    }

    private static (Type PageType, object? EffectiveParameter) ResolveDestination(AppPageKey pageKey, object? parameter)
        => pageKey switch
        {
            AppPageKey.Overview => (typeof(OverviewPage), parameter),
            AppPageKey.Apps => (typeof(AppsPage), parameter),
            AppPageKey.Settings => (typeof(SettingsPage), parameter),
            AppPageKey.Run => (typeof(RunPage), parameter),
            AppPageKey.Sdks => (typeof(SdksPage), parameter),
            AppPageKey.AiCli => (typeof(AiCliPage), parameter),
            _ => (typeof(PlaceholderPage), parameter),
        };
}
