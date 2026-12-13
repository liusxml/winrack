using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using Microsoft.Extensions.Logging;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Implements read-only Scoop filesystem scanning across User and Global scopes without spawning processes.
/// </summary>
public sealed partial class ScoopScanner : IScoopScanner
{
    private readonly IScoopPathResolver _pathResolver;
    private readonly CatalogIndexStore _catalogIndexStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ScoopScanner>? _logger;

    /// <summary>
    /// Initializes a new <see cref="ScoopScanner"/>.
    /// </summary>
    /// <param name="pathResolver">Scoop root resolver.</param>
    /// <param name="catalogIndexStore">Binary catalog index store.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    public ScoopScanner(
        IScoopPathResolver pathResolver,
        CatalogIndexStore catalogIndexStore,
        TimeProvider? timeProvider = null,
        ILogger<ScoopScanner>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(catalogIndexStore);

        _pathResolver = pathResolver;
        _catalogIndexStore = catalogIndexStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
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
    public ScoopStorageMetrics ScanStorageMetrics(ScoopRootResolution roots)
        => ScanStorageMetricsCore(roots, CancellationToken.None);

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
            return new ScoopWorkspaceSnapshot(_timeProvider.GetUtcNow(), null, failure, [], emptyCatalog, ScoopStorageMetrics.Empty);
        }

        var installedApps = ScanInstalledAppsCore(roots, cancellationToken);
        var catalog = await ScanCatalogAsync(roots, forceRefreshCatalog, cancellationToken).ConfigureAwait(false);
        var enrichedApps = EnrichInstalledAppsWithCatalogVersions(installedApps, catalog.Entries);
        var storageMetrics = ScanStorageMetricsCore(roots, cancellationToken);

        if (_logger is not null)
        {
            var brokenCount = enrichedApps.Count(static app => app.IsBroken);
            LogWorkspaceScanned(
                _logger,
                enrichedApps.Count,
                brokenCount,
                catalog.Buckets.Count,
                catalog.Entries.Count,
                catalog.WasRebuiltFromCorruption);
        }

        return new ScoopWorkspaceSnapshot(
            _timeProvider.GetUtcNow(),
            roots,
            RootResolutionFailure: null,
            enrichedApps,
            catalog,
            storageMetrics);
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
                if (IsScoopCoreDirectory(appDir))
                {
                    continue;
                }

                destination.Add(ScanSingleInstalledApp(appDir, safeRoot, scope));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Return entries gathered before transient directory failure.
        }
    }

    private static bool IsScoopCoreDirectory(string appDir)
    {
        var appName = Path.GetFileName(appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.Equals(appName, "scoop", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var currentDir = Path.Combine(appDir, "current");
        if (!Directory.Exists(currentDir) || !LocalPathGuard.IsSafeLocalDirectoryTarget(currentDir))
        {
            return false;
        }

        // Preserve manifest-backed synthetic or custom packages named "scoop".
        if (ManifestReader.ResolveInstalledManifestPath(currentDir) is not null)
        {
            return false;
        }

        return File.Exists(Path.Combine(currentDir, "bin", "scoop.ps1")) ||
               Directory.Exists(Path.Combine(currentDir, "libexec")) ||
               Directory.Exists(Path.Combine(currentDir, ".git"));
    }

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Scoop workspace scanned: {AppCount} apps ({BrokenCount} broken), {BucketCount} buckets, {CatalogCount} catalog entries (rebuilt={Rebuilt}).")]
    private static partial void LogWorkspaceScanned(
        ILogger logger,
        int appCount,
        int brokenCount,
        int bucketCount,
        int catalogCount,
        bool rebuilt);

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
                "Missing or invalid scoop-manifest.json / manifest.json.",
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
            BrokenReason: null,
            IsHeld: installMeta?.Hold == true);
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
            brokenReason,
            IsHeld: installMeta?.Hold == true);

    private static List<ScoopInstalledApp> EnrichInstalledAppsWithCatalogVersions(
        List<ScoopInstalledApp> installedApps,
        IReadOnlyList<ScoopCatalogEntry> catalogEntries)
    {
        if (installedApps.Count == 0 || catalogEntries.Count == 0)
        {
            return installedApps;
        }

        var byBucketAndName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byUniqueName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in catalogEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.PackageName) || string.IsNullOrWhiteSpace(entry.Version))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.BucketName))
            {
                byBucketAndName.TryAdd($"{entry.BucketName}/{entry.PackageName}", entry.Version);
            }

            if (!byUniqueName.TryAdd(entry.PackageName, entry.Version))
            {
                byUniqueName[entry.PackageName] = null;
            }
        }

        var enriched = new List<ScoopInstalledApp>(installedApps.Count);
        foreach (var app in installedApps)
        {
            if (app.IsBroken || string.IsNullOrWhiteSpace(app.Version))
            {
                enriched.Add(app);
                continue;
            }

            string? latestVersion = null;
            if (!string.IsNullOrWhiteSpace(app.Bucket) &&
                byBucketAndName.TryGetValue($"{app.Bucket}/{app.Name}", out var bucketMatch))
            {
                latestVersion = bucketMatch;
            }
            else if (byUniqueName.TryGetValue(app.Name, out var uniqueMatch))
            {
                latestVersion = uniqueMatch;
            }

            enriched.Add(latestVersion is null ? app : app with { LatestVersion = latestVersion });
        }

        return enriched;
    }

    private static ScoopStorageMetrics ScanStorageMetricsCore(
        ScoopRootResolution roots,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        cancellationToken.ThrowIfCancellationRequested();

        long cacheBytes = 0;
        var cacheFileCount = 0;
        var oldVersionDirCount = 0;
        var appsWithOldVersions = 0;

        ScanRootStorage(roots.UserRoot, ref cacheBytes, ref cacheFileCount, ref oldVersionDirCount, ref appsWithOldVersions, cancellationToken);
        ScanRootStorage(roots.GlobalRoot, ref cacheBytes, ref cacheFileCount, ref oldVersionDirCount, ref appsWithOldVersions, cancellationToken);

        return new ScoopStorageMetrics(cacheBytes, cacheFileCount, oldVersionDirCount, appsWithOldVersions);
    }

    private static void ScanRootStorage(
        string? rootDirectory,
        ref long cacheBytes,
        ref int cacheFileCount,
        ref int oldVersionDirCount,
        ref int appsWithOldVersions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) ||
            !LocalPathGuard.TryNormalizeLocalPath(rootDirectory, out var safeRoot))
        {
            return;
        }

        ScanCacheDirectory(Path.Combine(safeRoot, "cache"), ref cacheBytes, ref cacheFileCount, cancellationToken);
        ScanOldVersionDirectories(Path.Combine(safeRoot, "apps"), ref oldVersionDirCount, ref appsWithOldVersions, cancellationToken);
    }

    private static void ScanCacheDirectory(
        string cacheDirectory,
        ref long cacheBytes,
        ref int cacheFileCount,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cacheDirectory) || IsReparsePoint(cacheDirectory))
        {
            return;
        }

        var pending = new Stack<string>();
        pending.Push(cacheDirectory);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDir = pending.Pop();

            try
            {
                foreach (var filePath in Directory.EnumerateFiles(currentDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(filePath);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        cacheBytes += info.Length;
                        cacheFileCount++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Ignore transiently locked or inaccessible cache entries.
                    }
                }

                foreach (var childDir in Directory.EnumerateDirectories(currentDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsReparsePoint(childDir))
                    {
                        pending.Push(childDir);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore transiently inaccessible directories under cache.
            }
        }
    }

    private static void ScanOldVersionDirectories(
        string appsDirectory,
        ref int oldVersionDirCount,
        ref int appsWithOldVersions,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(appsDirectory) || IsReparsePoint(appsDirectory))
        {
            return;
        }

        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(appsDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(appDir))
                {
                    continue;
                }

                var activeVersion = JunctionVersionResolver.ResolveCurrentVersion(appDir);
                var appOldCount = CountOldVersionsForApp(appDir, activeVersion, cancellationToken);
                if (appOldCount > 0)
                {
                    oldVersionDirCount += appOldCount;
                    appsWithOldVersions++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transiently inaccessible apps directories.
        }
    }

    private static int CountOldVersionsForApp(
        string appDir,
        string? activeVersion,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(activeVersion))
        {
            return 0;
        }

        var oldCount = 0;
        try
        {
            foreach (var versionDir in Directory.EnumerateDirectories(appDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(versionDir))
                {
                    continue;
                }

                var folderName = Path.GetFileName(versionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(folderName) ||
                    folderName.Equals("current", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Equals(activeVersion, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                oldCount++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return oldCount;
        }

        return oldCount;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
    }
}
