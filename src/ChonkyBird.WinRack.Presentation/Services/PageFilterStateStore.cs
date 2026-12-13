using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;

namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Session-scoped filter and selection snapshot remembered for the Installed Scoop Apps page.
/// </summary>
/// <param name="SearchQuery">Last typed search query.</param>
/// <param name="ScopeFilter">Last selected Scoop installation scope filter.</param>
/// <param name="StatusFilter">Last selected lifecycle status filter.</param>
/// <param name="SelectedPackageName">Name of the last selected installed package, if any.</param>
public sealed record AppsInstalledFilterState(
    string SearchQuery,
    ScoopScopeFilter ScopeFilter,
    AppsInstalledStatusFilter StatusFilter,
    string? SelectedPackageName);

/// <summary>
/// Session-scoped filter and selection snapshot remembered for the Scoop Explore page.
/// </summary>
/// <param name="SearchQuery">Last typed catalog search query.</param>
/// <param name="SelectedBucketFilter">Last selected bucket filter, or <see langword="null"/> for all buckets.</param>
/// <param name="SelectedPackageName">Last selected catalog package name, if any.</param>
public sealed record AppsExploreFilterState(
    string SearchQuery,
    string? SelectedBucketFilter,
    string? SelectedPackageName);

/// <summary>
/// Session-scoped filter and selection snapshot remembered for the Win+R Run shortcuts page.
/// </summary>
/// <param name="SearchQuery">Last typed shortcut search query.</param>
/// <param name="OwnerFilter">Last selected shortcut ownership filter.</param>
/// <param name="SelectedAliasId">Last selected shortcut alias identifier, if any.</param>
public sealed record RunFilterState(
    string SearchQuery,
    RunOwnerFilter OwnerFilter,
    string? SelectedAliasId);

/// <summary>
/// Session-scoped filter and selection snapshot remembered for the vfox SDK Workbench page.
/// </summary>
/// <param name="InstalledSdkSearchQuery">Last typed SDK rail filter query.</param>
/// <param name="SelectedSdkName">Last selected installed SDK plugin name, if any.</param>
public sealed record SdksWorkbenchFilterState(
    string InstalledSdkSearchQuery,
    string? SelectedSdkName);

/// <summary>
/// Thread-safe in-memory singleton preserving cross-page search queries, filter selections, and active list selection
/// across navigation hops during a single GUI session without writing transient UI state to disk.
/// </summary>
public sealed class PageFilterStateStore
{
    private readonly Lock _syncLock = new();

    private AppsInstalledFilterState? _appsInstalled;
    private AppsExploreFilterState? _appsExplore;
    private RunFilterState? _run;
    private SdksWorkbenchFilterState? _sdksWorkbench;

    /// <summary>
    /// Returns the last saved filter state for the Installed Scoop Apps page, or <see langword="null"/> if none was saved.
    /// </summary>
    /// <returns>Saved state snapshot or <see langword="null"/>.</returns>
    public AppsInstalledFilterState? GetAppsInstalled()
    {
        lock (_syncLock)
        {
            return _appsInstalled;
        }
    }

    /// <summary>
    /// Saves the current filter and selection state for the Installed Scoop Apps page.
    /// </summary>
    /// <param name="state">State snapshot to retain for the active session.</param>
    public void SaveAppsInstalled(AppsInstalledFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_syncLock)
        {
            _appsInstalled = state;
        }
    }

    /// <summary>
    /// Returns the last saved filter state for the Scoop Explore page, or <see langword="null"/> if none was saved.
    /// </summary>
    /// <returns>Saved state snapshot or <see langword="null"/>.</returns>
    public AppsExploreFilterState? GetAppsExplore()
    {
        lock (_syncLock)
        {
            return _appsExplore;
        }
    }

    /// <summary>
    /// Saves the current filter and selection state for the Scoop Explore page.
    /// </summary>
    /// <param name="state">State snapshot to retain for the active session.</param>
    public void SaveAppsExplore(AppsExploreFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_syncLock)
        {
            _appsExplore = state;
        }
    }

    /// <summary>
    /// Returns the last saved filter state for the Win+R Run page, or <see langword="null"/> if none was saved.
    /// </summary>
    /// <returns>Saved state snapshot or <see langword="null"/>.</returns>
    public RunFilterState? GetRun()
    {
        lock (_syncLock)
        {
            return _run;
        }
    }

    /// <summary>
    /// Saves the current filter and selection state for the Win+R Run page.
    /// </summary>
    /// <param name="state">State snapshot to retain for the active session.</param>
    public void SaveRun(RunFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_syncLock)
        {
            _run = state;
        }
    }

    /// <summary>
    /// Returns the last saved filter state for the SDK Workbench page, or <see langword="null"/> if none was saved.
    /// </summary>
    /// <returns>Saved state snapshot or <see langword="null"/>.</returns>
    public SdksWorkbenchFilterState? GetSdksWorkbench()
    {
        lock (_syncLock)
        {
            return _sdksWorkbench;
        }
    }

    /// <summary>
    /// Saves the current filter and selection state for the SDK Workbench page.
    /// </summary>
    /// <param name="state">State snapshot to retain for the active session.</param>
    public void SaveSdksWorkbench(SdksWorkbenchFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_syncLock)
        {
            _sdksWorkbench = state;
        }
    }

    /// <summary>
    /// Clears all remembered page filter and selection snapshots.
    /// </summary>
    public void Clear()
    {
        lock (_syncLock)
        {
            _appsInstalled = null;
            _appsExplore = null;
            _run = null;
            _sdksWorkbench = null;
        }
    }
}
