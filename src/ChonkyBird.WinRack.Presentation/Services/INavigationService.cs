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
    /// Temporary Phase 1 placeholder page for upcoming domains.
    /// </summary>
    Placeholder = 5,

    /// <summary>
    /// Offline workstation overview dashboard summarizing apps, SDKs, shortcuts, health, and proxy alignment.
    /// </summary>
    Overview = 6,

    /// <summary>
    /// First-level terminal tools, optional productivity kit, and managed PowerShell <c>$PROFILE</c> page.
    /// </summary>
    Terminal = 7,

    /// <summary>
    /// Embedded four-step initialization wizard hosted inside <c>MainWindow</c>.
    /// </summary>
    Onboarding = 8,
}

/// <summary>
/// Identifies sub-tabs inside the Apps hub page.
/// </summary>
public enum AppsSubTab
{
    /// <summary>
    /// Installed Scoop packages tab.
    /// </summary>
    Installed = 0,

    /// <summary>
    /// Local Scoop catalog exploration tab.
    /// </summary>
    Explore = 1,

    /// <summary>
    /// Scoop buckets management tab.
    /// </summary>
    Buckets = 2,

    /// <summary>
    /// Scoop configuration, cleanup, and Checkup maintenance tab.
    /// </summary>
    Maintenance = 3,
}

/// <summary>
/// Identifies top-level tabs inside the SDKs workbench page.
/// </summary>
public enum SdksSubTab
{
    /// <summary>
    /// SDK plugins, versions, aliases, and external link workbench tab.
    /// </summary>
    Workbench = 0,

    /// <summary>
    /// <c>vfox doctor</c> and <c>PATH</c> shadow conflict diagnostics tab.
    /// </summary>
    Diagnostics = 1,

    /// <summary>
    /// <c>config.yaml</c> configuration and shell activation snippets tab.
    /// </summary>
    Settings = 2,
}

/// <summary>
/// Identifies top-level tabs inside the AI &amp; CLI companion page.
/// </summary>
public enum AiCliSubTab
{
    /// <summary>
    /// CLI command reference, L0–L3 tier guide, and <c>SKILL.md</c> preview tab.
    /// </summary>
    Reference = 0,

    /// <summary>
    /// Cross-role operational audit log tab.
    /// </summary>
    AuditLog = 1,
}

/// <summary>
/// Typed deep-link navigation payload targeting a specific tab or item within the Apps hub.
/// </summary>
/// <param name="Tab">Target Apps sub-tab.</param>
/// <param name="SearchQuery">Optional initial search/filter query.</param>
/// <param name="SelectedPackageName">Optional package name to pre-select.</param>
/// <param name="FilterUpdatesOnly">When <see langword="true"/>, filters Installed apps to pending updates.</param>
public sealed record AppsNavigationRequest(
    AppsSubTab Tab = AppsSubTab.Installed,
    string? SearchQuery = null,
    string? SelectedPackageName = null,
    bool FilterUpdatesOnly = false);

/// <summary>
/// Typed deep-link navigation payload targeting a specific tab or SDK inside the SDKs workbench.
/// </summary>
/// <param name="Tab">Target SDKs tab.</param>
/// <param name="SelectedSdkName">Optional installed SDK name to pre-select.</param>
public sealed record SdksNavigationRequest(
    SdksSubTab Tab = SdksSubTab.Workbench,
    string? SelectedSdkName = null);

/// <summary>
/// Typed deep-link navigation payload targeting the Win+R Run shortcuts workbench.
/// </summary>
/// <param name="SearchQuery">Optional filter query.</param>
/// <param name="SelectedAliasId">Optional shortcut alias identifier to pre-select.</param>
/// <param name="FilterBrokenOnly">When <see langword="true"/>, focuses broken shortcuts.</param>
public sealed record RunNavigationRequest(
    string? SearchQuery = null,
    string? SelectedAliasId = null,
    bool FilterBrokenOnly = false);

/// <summary>
/// Typed deep-link navigation payload targeting a tab inside the AI &amp; CLI companion page.
/// </summary>
/// <param name="Tab">Target AI &amp; CLI tab.</param>
public sealed record AiCliNavigationRequest(
    AiCliSubTab Tab = AiCliSubTab.Reference);

/// <summary>
/// Typed deep-link navigation payload targeting a section inside the Settings page.
/// </summary>
/// <param name="FocusSection">Optional section key (for example <c>proxy</c>, <c>rollback</c>, or <c>scoop-root</c>).</param>
public sealed record SettingsNavigationRequest(
    string? FocusSection = null);

/// <summary>
/// Typed deep-link navigation payload targeting a section inside the Terminal Tools page.
/// </summary>
/// <param name="FocusSection">Optional section key (for example <c>infra</c>, <c>kit</c>, or <c>profile</c>).</param>
public sealed record TerminalNavigationRequest(
    string? FocusSection = null);

/// <summary>
/// Typed navigation payload launching the embedded four-step onboarding wizard inside <c>MainWindow</c>.
/// </summary>
/// <param name="IsFullScreenColdStart">
/// <see langword="true"/> on initial cold start when shell chrome (navigation pane, global search, and drawer) is hidden;
/// <see langword="false"/> when re-opened from Settings with a return-to-workbench option.
/// </param>
public sealed record OnboardingNavigationRequest(
    bool IsFullScreenColdStart = false);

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
