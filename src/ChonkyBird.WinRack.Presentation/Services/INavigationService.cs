namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Identifies top-level navigation destinations inside the desktop shell.
/// </summary>
public enum AppPageKey
{
    /// <summary>
    /// Scoop applications, explore, buckets, and maintenance hub.
    /// </summary>
    Apps = 0,

    /// <summary>
    /// VersionFox SDK manager page.
    /// </summary>
    Sdks = 1,

    /// <summary>
    /// Win+R curated launcher shortcuts page.
    /// </summary>
    Run = 2,

    /// <summary>
    /// AI &amp; CLI companion reference and diagnostics export page.
    /// </summary>
    AiCli = 3,

    /// <summary>
    /// Application settings, rollback snapshots, and update checker page.
    /// </summary>
    Settings = 4,

    /// <summary>
    /// Temporary Phase 1 placeholder page for upcoming Phase 2–4 domains.
    /// </summary>
    Placeholder = 5,
}

/// <summary>
/// Describes a completed navigation transition raised by <see cref="INavigationService"/>.
/// </summary>
public sealed class AppNavigationEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new <see cref="AppNavigationEventArgs"/>.
    /// </summary>
    /// <param name="pageKey">Destination page key.</param>
    /// <param name="parameter">Optional navigation payload.</param>
    public AppNavigationEventArgs(AppPageKey pageKey, object? parameter = null)
    {
        PageKey = pageKey;
        Parameter = parameter;
    }

    /// <summary>
    /// Gets the destination page key.
    /// </summary>
    public AppPageKey PageKey { get; }

    /// <summary>
    /// Gets the optional navigation payload.
    /// </summary>
    public object? Parameter { get; }
}

/// <summary>
/// Carries domain metadata for <see cref="ViewModels.Shell.PlaceholderPageViewModel"/>.
/// </summary>
/// <param name="FeatureDomainKey">Domain resource key prefix (for example <c>Sdks</c>, <c>Run</c>, or <c>AiCli</c>).</param>
/// <param name="TargetPhaseLabel">Target delivery phase label displayed on the placeholder badge (for example <c>Phase 3</c>).</param>
public sealed record PlaceholderNavigationRequest(string FeatureDomainKey, string TargetPhaseLabel);

/// <summary>
/// Abstracts page navigation cleanly without coupling Presentation ViewModels to WinUI frame types.
/// </summary>
public interface INavigationService
{
    /// <summary>
    /// Gets the currently active page key.
    /// </summary>
    AppPageKey CurrentPage { get; }

    /// <summary>
    /// Gets the navigation parameter supplied with the current navigation transition.
    /// </summary>
    object? CurrentParameter { get; }

    /// <summary>
    /// Raised after a navigation transition succeeds.
    /// </summary>
    event EventHandler<AppNavigationEventArgs>? Navigated;

    /// <summary>
    /// Navigates to the specified <paramref name="pageKey"/> with an optional <paramref name="parameter"/>.
    /// </summary>
    /// <param name="pageKey">Destination page identifier.</param>
    /// <param name="parameter">Optional navigation argument.</param>
    /// <returns><see langword="true"/> when navigation succeeded; otherwise <see langword="false"/>.</returns>
    bool NavigateTo(AppPageKey pageKey, object? parameter = null);
}
