using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Scoop.Models;

/// <summary>
/// Identifies whether a Scoop package installation or root lives in user or global scope.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScoopScope>))]
public enum ScoopScope
{
    /// <summary>
    /// Current user Scoop installation (<c>SCOOP</c> / <c>%USERPROFILE%\scoop</c>).
    /// </summary>
    [JsonStringEnumMemberName("user")]
    User = 0,

    /// <summary>
    /// System-wide global Scoop installation (<c>SCOOP_GLOBAL</c> / <c>%ProgramData%\scoop</c>).
    /// </summary>
    [JsonStringEnumMemberName("global")]
    Global = 1,
}

/// <summary>
/// Describes which probe tier resolved the active user Scoop root directory.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScoopRootSource>))]
public enum ScoopRootSource
{
    /// <summary>
    /// No valid root source could be resolved.
    /// </summary>
    [JsonStringEnumMemberName("none")]
    None = 0,

    /// <summary>
    /// Explicitly configured in <c>settings.json</c> via <c>customScoopRoot</c>.
    /// </summary>
    [JsonStringEnumMemberName("custom_setting")]
    CustomSetting = 1,

    /// <summary>
    /// Resolved from the <c>SCOOP</c> environment variable.
    /// </summary>
    [JsonStringEnumMemberName("environment_variable")]
    EnvironmentVariable = 2,

    /// <summary>
    /// Resolved from Scoop's <c>config.json</c> (<c>root_path</c>).
    /// </summary>
    [JsonStringEnumMemberName("scoop_config_file")]
    ScoopConfigFile = 3,

    /// <summary>
    /// Inferred from a Scoop shim discovered on <c>PATH</c>.
    /// </summary>
    [JsonStringEnumMemberName("path_inference")]
    PathInference = 4,

    /// <summary>
    /// Default fallback path (<c>%USERPROFILE%\scoop</c>).
    /// </summary>
    [JsonStringEnumMemberName("default_user_profile")]
    DefaultUserProfile = 5,
}

/// <summary>
/// Represents the resolved user and global Scoop installation roots.
/// </summary>
/// <param name="UserRoot">Resolved user Scoop root directory, if any.</param>
/// <param name="UserRootSource">Resolution tier that selected <paramref name="UserRoot"/>.</param>
/// <param name="UserRootExists">Whether <c>apps\scoop\current</c> exists beneath <paramref name="UserRoot"/>.</param>
/// <param name="GlobalRoot">Resolved global Scoop root directory.</param>
/// <param name="GlobalRootExists">Whether <c>apps</c> exists beneath <paramref name="GlobalRoot"/>.</param>
public sealed record ScoopRootResolution(
    string? UserRoot,
    ScoopRootSource UserRootSource,
    bool UserRootExists,
    string? GlobalRoot,
    bool GlobalRootExists);

/// <summary>
/// Represents a single entry declared in a Scoop manifest <c>shortcuts</c> array.
/// </summary>
/// <param name="Target">Relative target executable or script inside the app directory.</param>
/// <param name="Name">Display name of the shortcut.</param>
/// <param name="Arguments">Optional launch arguments.</param>
/// <param name="Icon">Optional relative icon file path.</param>
public sealed record ScoopShortcutSpec(
    string Target,
    string? Name,
    string? Arguments,
    string? Icon);

/// <summary>
/// Represents the result of resolving a Scoop app's primary desktop executable.
/// </summary>
/// <param name="PrimaryExecutablePath">Full path to the unambiguous primary executable, or <see langword="null"/>.</param>
/// <param name="CandidateRelativePaths">Relative paths of candidate executables when multiple possibilities exist.</param>
/// <param name="IsAmbiguous">Whether multiple candidate executables require explicit user/CLI selection.</param>
public sealed record ScoopPrimaryExecutableResolution(
    string? PrimaryExecutablePath,
    IReadOnlyList<string> CandidateRelativePaths,
    bool IsAmbiguous);

/// <summary>
/// Represents parsed metadata from a Scoop package <c>manifest.json</c>.
/// </summary>
/// <param name="Version">Declared package version.</param>
/// <param name="Description">Package summary description.</param>
/// <param name="Homepage">Project homepage URL.</param>
/// <param name="License">Package license identifier or expression.</param>
/// <param name="BinEntries">Relative binary entries extracted from top-level and architecture blocks.</param>
/// <param name="Shortcuts">Shortcut entries extracted from architecture-preferred and top-level blocks.</param>
/// <param name="Notes">Declared post-install <c>notes</c> strings.</param>
/// <param name="Architectures">Declared architecture keys (for example <c>64bit</c>, <c>arm64</c>, <c>32bit</c>).</param>
public sealed record ScoopManifestData(
    string Version,
    string Description,
    string Homepage,
    string License,
    IReadOnlyList<string> BinEntries,
    IReadOnlyList<ScoopShortcutSpec> Shortcuts,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Architectures);

/// <summary>
/// Represents an installed Scoop package scanned from disk.
/// </summary>
/// <param name="Name">Application directory name.</param>
/// <param name="Scope">Installation scope (<see cref="ScoopScope.User"/> or <see cref="ScoopScope.Global"/>).</param>
/// <param name="Version">Resolved installed version.</param>
/// <param name="AppDirectory">Path to <c>apps\&lt;name&gt;</c>.</param>
/// <param name="CurrentDirectory">Path to <c>apps\&lt;name&gt;\current</c>, if present.</param>
/// <param name="PersistDirectory">Path to <c>persist\&lt;name&gt;</c>.</param>
/// <param name="Bucket">Origin bucket name recorded in <c>install.json</c>, if known.</param>
/// <param name="Architecture">Installed architecture recorded in <c>install.json</c>, if known.</param>
/// <param name="Description">Package description from <c>manifest.json</c>.</param>
/// <param name="Homepage">Package homepage URL from <c>manifest.json</c>.</param>
/// <param name="License">Package license string from <c>manifest.json</c>.</param>
/// <param name="Notes">Raw <c>notes</c> lines from <c>manifest.json</c>.</param>
/// <param name="PrimaryExecutable">Primary desktop executable resolution.</param>
/// <param name="IsBroken">Whether required metadata or directories are missing or corrupted.</param>
/// <param name="BrokenReason">Diagnostic explanation when <paramref name="IsBroken"/> is <see langword="true"/>.</param>
/// <param name="IsHeld">Whether the package is pinned via <c>scoop hold</c> (<c>install.json</c> <c>hold: true</c>).</param>
/// <param name="LatestVersion">Latest version matched from the local <c>WRC1</c> catalog index, if available.</param>
public sealed record ScoopInstalledApp(
    string Name,
    ScoopScope Scope,
    string? Version,
    string AppDirectory,
    string? CurrentDirectory,
    string PersistDirectory,
    string? Bucket,
    string? Architecture,
    string? Description,
    string? Homepage,
    string? License,
    IReadOnlyList<string> Notes,
    ScoopPrimaryExecutableResolution PrimaryExecutable,
    bool IsBroken,
    string? BrokenReason,
    bool IsHeld = false,
    string? LatestVersion = null)
{
    /// <summary>
    /// Gets a value indicating whether a newer local catalog version is available for this healthy, unheld application.
    /// </summary>
    public bool HasUpdate =>
        !IsBroken &&
        !IsHeld &&
        !string.IsNullOrWhiteSpace(Version) &&
        !string.IsNullOrWhiteSpace(LatestVersion) &&
        ScoopVersionComparer.Instance.Compare(LatestVersion, Version) > 0;
}

/// <summary>
/// Represents a discovered local Scoop bucket and its fingerprint metadata.
/// </summary>
/// <param name="Name">Bucket directory name.</param>
/// <param name="RootDirectory">Bucket root path (<c>buckets\&lt;name&gt;</c>).</param>
/// <param name="ManifestDirectory">Directory containing package <c>.json</c> manifests.</param>
/// <param name="OriginUrl">Configured Git <c>origin</c> URL, if available.</param>
/// <param name="Fingerprint">Computed bucket fingerprint (<c>git:&lt;sha&gt;</c> or <c>dir:&lt;count&gt;:&lt;ticks&gt;</c>).</param>
/// <param name="ManifestCount">Count of package <c>.json</c> manifests in <paramref name="ManifestDirectory"/>.</param>
/// <param name="LastModifiedUtc">Latest timestamp observed across bucket manifests.</param>
/// <param name="IsGitRepository">Whether the bucket is backed by a Git repository metadata directory or file.</param>
public sealed record ScoopBucketInfo(
    string Name,
    string RootDirectory,
    string ManifestDirectory,
    string? OriginUrl,
    string Fingerprint,
    int ManifestCount,
    DateTimeOffset LastModifiedUtc,
    bool IsGitRepository);

/// <summary>
/// Represents an indexed Scoop package manifest entry stored in the <c>WRC1</c> binary catalog.
/// </summary>
/// <param name="BucketName">Owning bucket name.</param>
/// <param name="PackageName">Package manifest name without <c>.json</c>.</param>
/// <param name="Version">Declared version string.</param>
/// <param name="Description">Package description.</param>
/// <param name="Homepage">Package homepage URL.</param>
/// <param name="License">Package license identifier.</param>
/// <param name="Architecture">Supported architecture summary.</param>
/// <param name="HasShortcuts">Whether the manifest declares desktop shortcuts.</param>
public sealed record ScoopCatalogEntry(
    string BucketName,
    string PackageName,
    string Version,
    string Description,
    string Homepage,
    string License,
    string Architecture,
    bool HasShortcuts);

/// <summary>
/// Represents the compiled <c>WRC1</c> Scoop catalog index snapshot.
/// </summary>
/// <param name="BuiltAtUtc">UTC timestamp when the index snapshot was built or loaded.</param>
/// <param name="Buckets">Buckets covered by this catalog snapshot.</param>
/// <param name="Entries">Indexed catalog entries across all scanned buckets.</param>
/// <param name="WasRebuiltFromCorruption">Whether an invalid or corrupt <c>WRC1</c> index file triggered a rebuild.</param>
public sealed record ScoopCatalogSnapshot(
    DateTimeOffset BuiltAtUtc,
    IReadOnlyList<ScoopBucketInfo> Buckets,
    IReadOnlyList<ScoopCatalogEntry> Entries,
    bool WasRebuiltFromCorruption);

/// <summary>
/// Summarizes reclaimable local Scoop cache and old-version directory storage across User and Global roots.
/// </summary>
/// <param name="CacheBytes">Total bytes currently stored under Scoop <c>cache</c> directories.</param>
/// <param name="CacheFileCount">Total files currently stored under Scoop <c>cache</c> directories.</param>
/// <param name="OldVersionDirectoryCount">Count of non-active sibling version directories under <c>apps\&lt;name&gt;\</c>.</param>
/// <param name="AppsWithOldVersionsCount">Count of distinct installed applications that retain at least one old version directory.</param>
public sealed record ScoopStorageMetrics(
    long CacheBytes,
    int CacheFileCount,
    int OldVersionDirectoryCount,
    int AppsWithOldVersionsCount)
{
    /// <summary>
    /// Gets an empty <see cref="ScoopStorageMetrics"/> snapshot with all counters at zero.
    /// </summary>
    public static ScoopStorageMetrics Empty { get; } = new(0, 0, 0, 0);
}

/// <summary>
/// Represents a combined point-in-time Scoop workspace state containing roots, installed apps, and catalog entries.
/// </summary>
/// <param name="RefreshedAtUtc">UTC timestamp when the workspace scan completed.</param>
/// <param name="Roots">Resolved Scoop roots, or <see langword="null"/> when root resolution failed.</param>
/// <param name="RootResolutionFailure">Failure details when root resolution was blocked (for example invalid <c>customScoopRoot</c>).</param>
/// <param name="InstalledApps">Installed User and Global apps.</param>
/// <param name="Catalog">Catalog index snapshot.</param>
/// <param name="StorageMetrics">Optional local cache and old-version storage metrics across User and Global roots.</param>
public sealed record ScoopWorkspaceSnapshot(
    DateTimeOffset RefreshedAtUtc,
    ScoopRootResolution? Roots,
    WinRackFailure? RootResolutionFailure,
    IReadOnlyList<ScoopInstalledApp> InstalledApps,
    ScoopCatalogSnapshot Catalog,
    ScoopStorageMetrics? StorageMetrics = null);

internal sealed record ScoopInstallMetadataDto
{
    public string? Bucket { get; init; }

    public string? Architecture { get; init; }

    public bool? Hold { get; init; }

    public string? Url { get; init; }
}

internal sealed record ScoopUserConfigDto
{
    [JsonPropertyName("root_path")]
    public string? RootPath { get; init; }

    [JsonPropertyName("global_path")]
    public string? GlobalPath { get; init; }
}
