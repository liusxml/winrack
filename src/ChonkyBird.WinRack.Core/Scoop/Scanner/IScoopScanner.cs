using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Scans local Scoop installations (user and global scopes), buckets, and the binary <c>WRC1</c> catalog index.
/// </summary>
public interface IScoopScanner
{
    /// <summary>
    /// Scans all installed User and Global Scoop applications beneath <paramref name="roots"/>.
    /// </summary>
    /// <param name="roots">Resolved Scoop roots.</param>
    /// <returns>Sorted list of installed Scoop applications.</returns>
    IReadOnlyList<ScoopInstalledApp> ScanInstalledApps(ScoopRootResolution roots);

    /// <summary>
    /// Discovers local Scoop buckets and resolves their Git or directory fingerprints.
    /// </summary>
    /// <param name="roots">Resolved Scoop roots.</param>
    /// <returns>Sorted list of local bucket metadata entries.</returns>
    IReadOnlyList<ScoopBucketInfo> ScanBuckets(ScoopRootResolution roots);

    /// <summary>
    /// Refreshes the <c>WRC1</c> catalog index for buckets discovered under <paramref name="roots"/>.
    /// </summary>
    /// <param name="roots">Resolved Scoop roots.</param>
    /// <param name="forceRefresh">When <see langword="true"/>, bypasses cached buckets and re-parses all manifests.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Refreshed <see cref="ScoopCatalogSnapshot"/>.</returns>
    Task<ScoopCatalogSnapshot> ScanCatalogAsync(
        ScoopRootResolution roots,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scans local Scoop <c>cache</c> and non-active version directories across User and Global roots without spawning processes.
    /// </summary>
    /// <param name="roots">Resolved Scoop roots.</param>
    /// <returns>Reclaimable cache and old-version metrics.</returns>
    ScoopStorageMetrics ScanStorageMetrics(ScoopRootResolution roots);

    /// <summary>
    /// Resolves Scoop roots and scans installed apps and catalog buckets into a unified <see cref="ScoopWorkspaceSnapshot"/>.
    /// </summary>
    /// <param name="settings">Optional WinRack settings containing <c>customScoopRoot</c>.</param>
    /// <param name="forceRefreshCatalog">When <see langword="true"/>, forces a full catalog re-index.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Complete point-in-time <see cref="ScoopWorkspaceSnapshot"/>.</returns>
    Task<ScoopWorkspaceSnapshot> ScanWorkspaceAsync(
        WinRackSettings? settings = null,
        bool forceRefreshCatalog = false,
        CancellationToken cancellationToken = default);
}
