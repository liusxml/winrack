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
    {
        ArgumentNullException.ThrowIfNull(roots);

        var apps = new List<ScoopInstalledApp>();

        if (!string.IsNullOrWhiteSpace(roots.UserRoot))
        {
            ScanRootApps(roots.UserRoot, ScoopScope.User, apps);
        }

        if (!string.IsNullOrWhiteSpace(roots.GlobalRoot))
        {
            ScanRootApps(roots.GlobalRoot, ScoopScope.Global, apps);
        }

        apps.Sort(static (a, b) =>
        {
            var scopeCmp = a.Scope.CompareTo(b.Scope);
            return scopeCmp != 0 ? scopeCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return apps;
    }

    /// <inheritdoc />
    public IReadOnlyList<ScoopBucketInfo> ScanBuckets(ScoopRootResolution roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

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

    /// <inheritdoc />
    public Task<ScoopCatalogSnapshot> ScanCatalogAsync(
        ScoopRootResolution roots,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var buckets = ScanBuckets(roots);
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

        var installedApps = ScanInstalledApps(roots);
        var catalog = await ScanCatalogAsync(roots, forceRefreshCatalog, cancellationToken).ConfigureAwait(false);

        return new ScoopWorkspaceSnapshot(
            _timeProvider.GetUtcNow(),
            roots,
            RootResolutionFailure: null,
            installedApps,
            catalog);
    }

    private static void ScanRootApps(string rootDirectory, ScoopScope scope, List<ScoopInstalledApp> destination)
    {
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
            currentDirectory = currentDirCandidate;
            activeDirectory = currentDirCandidate;
        }
        else if (resolvedVersion is not null)
        {
            var versionDirCandidate = Path.Combine(appDir, resolvedVersion);
            if (Directory.Exists(versionDirCandidate))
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

        var installMeta = ManifestReader.TryReadInstallMetadata(Path.Combine(activeDirectory, "install.json"));
        var manifest = ManifestReader.TryReadManifest(Path.Combine(activeDirectory, "manifest.json"), installMeta?.Architecture);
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
