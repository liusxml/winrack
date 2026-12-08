using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Implements read-only Scoop filesystem scanning across User and Global scopes without spawning processes.
/// </summary>
public sealed class ScoopScanner : IScoopScanner
{
    private readonly IScoopPathResolver _pathResolver;
    private readonly CatalogIndexStore _catalogIndexStore;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="ScoopScanner"/>.
    /// </summary>
    /// <param name="pathResolver">Scoop root resolver.</param>
    /// <param name="catalogIndexStore">Binary catalog index store.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public ScoopScanner(
        IScoopPathResolver pathResolver,
        CatalogIndexStore catalogIndexStore,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(catalogIndexStore);

        _pathResolver = pathResolver;
        _catalogIndexStore = catalogIndexStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public IReadOnlyList<ScoopInstalledApp> ScanInstalledApps(ScoopRootResolution roots)
        => ScanInstalledAppsCore(roots, CancellationToken.None);

    /// <inheritdoc />
    public IReadOnlyList<ScoopBucketInfo> ScanBuckets(ScoopRootResolution roots)
        => ScanBucketsCore(roots, CancellationToken.None);

    /// <inheritdoc />
    public Task<ScoopCatalogSnapshot> ScanCatalogAsync(
        ScoopRootResolution roots,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        cancellationToken.ThrowIfCancellationRequested();

        var buckets = ScanBucketsCore(roots, cancellationToken);
        return _catalogIndexStore.BuildOrRefreshAsync(buckets, forceRefresh, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ScoopWorkspaceSnapshot> ScanWorkspaceAsync(
        WinRackSettings? settings = null,
        bool forceRefreshCatalog = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rootResult = _pathResolver.Resolve(settings);
        if (!rootResult.TryGetSuccess(out var roots) || roots is null)
        {
            rootResult.TryGetFailure(out var failure);
            var emptyCatalog = new ScoopCatalogSnapshot(_timeProvider.GetUtcNow(), [], [], WasRebuiltFromCorruption: false);
            return new ScoopWorkspaceSnapshot(_timeProvider.GetUtcNow(), null, failure, [], emptyCatalog);
        }

        var installedApps = ScanInstalledAppsCore(roots, cancellationToken);
        var catalog = await ScanCatalogAsync(roots, forceRefreshCatalog, cancellationToken).ConfigureAwait(false);

        return new ScoopWorkspaceSnapshot(
            _timeProvider.GetUtcNow(),
            roots,
            RootResolutionFailure: null,
            installedApps,
            catalog);
    }

    private static List<ScoopInstalledApp> ScanInstalledAppsCore(ScoopRootResolution roots, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        cancellationToken.ThrowIfCancellationRequested();

        var apps = new List<ScoopInstalledApp>();

        if (!string.IsNullOrWhiteSpace(roots.UserRoot))
        {
            ScanRootApps(roots.UserRoot, ScoopScope.User, apps, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(roots.GlobalRoot))
        {
            ScanRootApps(roots.GlobalRoot, ScoopScope.Global, apps, cancellationToken);
        }

        apps.Sort(static (a, b) =>
        {
            var scopeCmp = a.Scope.CompareTo(b.Scope);
            return scopeCmp != 0 ? scopeCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return apps;
    }

    private static List<ScoopBucketInfo> ScanBucketsCore(ScoopRootResolution roots, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        cancellationToken.ThrowIfCancellationRequested();

        var buckets = new List<ScoopBucketInfo>();
        if (string.IsNullOrWhiteSpace(roots.UserRoot) ||
            !LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeUserRoot))
        {
            return buckets;
        }

        var bucketsDir = Path.Combine(safeUserRoot, "buckets");
        if (!Directory.Exists(bucketsDir))
        {
            return buckets;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(bucketsDir))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var info = BucketFingerprintResolver.Resolve(dir);
                if (info is not null)
                {
                    buckets.Add(info);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return buckets;
        }

        buckets.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return buckets;
    }

    private static void ScanRootApps(
        string rootDirectory,
        ScoopScope scope,
        List<ScoopInstalledApp> destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!LocalPathGuard.TryNormalizeLocalPath(rootDirectory, out var safeRoot))
        {
            return;
        }

        var appsDirectory = Path.Combine(safeRoot, "apps");
        if (!Directory.Exists(appsDirectory))
        {
            return;
        }

        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(appsDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                destination.Add(ScanSingleInstalledApp(appDir, safeRoot, scope));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Return entries gathered before transient directory failure.
        }
    }

    private static ScoopInstalledApp ScanSingleInstalledApp(string appDir, string safeRoot, ScoopScope scope)
    {
        var appName = Path.GetFileName(appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var persistDir = Path.Combine(safeRoot, "persist", appName);
        var resolvedVersion = JunctionVersionResolver.ResolveCurrentVersion(appDir);

        var currentDirCandidate = Path.Combine(appDir, "current");
        string? activeDirectory = null;
        string? currentDirectory = null;

        if (Directory.Exists(currentDirCandidate))
        {
            if (!LocalPathGuard.IsSafeLocalDirectoryTarget(currentDirCandidate))
            {
                return CreateBrokenApp(
                    appName,
                    scope,
                    version: null,
                    appDir,
                    currentDirectory: null,
                    persistDir,
                    "Unsafe current junction target outside local drives.");
            }

            currentDirectory = currentDirCandidate;
            activeDirectory = currentDirCandidate;
        }
        else if (resolvedVersion is not null)
        {
            var versionDirCandidate = Path.Combine(appDir, resolvedVersion);
            if (LocalPathGuard.IsSafeLocalDirectoryTarget(versionDirCandidate) && Directory.Exists(versionDirCandidate))
            {
                activeDirectory = versionDirCandidate;
            }
        }

        if (activeDirectory is null)
        {
            return CreateBrokenApp(
                appName,
                scope,
                resolvedVersion,
                appDir,
                currentDirectory: null,
                persistDir,
                "Missing current junction or version directory.");
        }

        var installMetaPath = ManifestReader.ResolveInstalledMetadataPath(activeDirectory);
        var installMeta = installMetaPath is not null ? ManifestReader.TryReadInstallMetadata(installMetaPath) : null;
        var manifestPath = ManifestReader.ResolveInstalledManifestPath(activeDirectory);
        var manifest = manifestPath is not null ? ManifestReader.TryReadManifest(manifestPath, installMeta?.Architecture) : null;
        if (manifest is null)
        {
            return CreateBrokenApp(
                appName,
                scope,
                resolvedVersion,
                appDir,
                currentDirectory,
                persistDir,
                "Missing or invalid manifest.json.",
                installMeta);
        }

        string? effectiveVersion;
        if (!string.IsNullOrWhiteSpace(resolvedVersion))
        {
            effectiveVersion = resolvedVersion;
        }
        else if (!string.IsNullOrWhiteSpace(manifest.Version))
        {
            effectiveVersion = manifest.Version;
        }
        else
        {
            effectiveVersion = null;
        }

        var primaryExe = ManifestReader.ResolvePrimaryExecutable(activeDirectory, manifest);

        return new ScoopInstalledApp(
            appName,
            scope,
            effectiveVersion,
            appDir,
            currentDirectory,
            persistDir,
            installMeta?.Bucket,
            installMeta?.Architecture,
            manifest.Description,
            manifest.Homepage,
            manifest.License,
            manifest.Notes,
            primaryExe,
            IsBroken: false,
            BrokenReason: null);
    }

    private static ScoopInstalledApp CreateBrokenApp(
        string name,
        ScoopScope scope,
        string? version,
        string appDir,
        string? currentDirectory,
        string persistDir,
        string brokenReason,
        ScoopInstallMetadataDto? installMeta = null)
        => new(
            name,
            scope,
            version,
            appDir,
            currentDirectory,
            persistDir,
            installMeta?.Bucket,
            installMeta?.Architecture,
            Description: null,
            Homepage: null,
            License: null,
            Notes: [],
            new ScoopPrimaryExecutableResolution(null, [], IsAmbiguous: false),
            IsBroken: true,
            brokenReason);
}
