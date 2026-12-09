using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Routing;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Runner;

namespace ChonkyBird.WinRack.Core.Orchestration.Security;

/// <summary>
/// Risk classification tiers enforced by <see cref="HeadlessPolicyGuard"/> for headless CLI invocations.
/// </summary>
public enum HeadlessRiskLevel
{
    /// <summary>
    /// Strictly read-only inspection or query (<c>L0</c>).
    /// </summary>
    L0ReadOnly = 0,

    /// <summary>
    /// Launches an allowlisted shortcut entry by <c>aliasId</c> (<c>L1</c>).
    /// </summary>
    L1SafeLaunch = 1,

    /// <summary>
    /// Guarded headless mutation restricted to verified official origins and safe scopes (<c>L2</c>).
    /// </summary>
    L2GuardedWrite = 2,

    /// <summary>
    /// High-risk or privileged operation restricted exclusively to the interactive desktop UI (<c>L3</c>).
    /// </summary>
    L3InteractiveOnly = 3,
}

/// <summary>
/// Named <c>L3</c> operations explicitly blocked in headless CLI mode and mapped to
/// <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.
/// </summary>
public enum HeadlessL3Operation
{
    /// <summary>
    /// Installing from or adding third-party/unofficial Scoop buckets.
    /// </summary>
    ThirdPartyBucket = 0,

    /// <summary>
    /// Registering arbitrary local executables, directories, or URLs into <c>run/</c>.
    /// </summary>
    ArbitraryLocalShortcutAdd = 1,

    /// <summary>
    /// Linking arbitrary local directories into <c>vfox</c> (<c>vfox link</c>).
    /// </summary>
    ExternalSdkLink = 2,

    /// <summary>
    /// Rolling back system/configuration state from <c>snapshots/</c>.
    /// </summary>
    JournalRollback = 3,

    /// <summary>
    /// Triggering UAC elevation worker actions (<c>LongPaths</c>, <c>DeveloperMode</c>, Defender exclusion).
    /// </summary>
    UacElevation = 4,

    /// <summary>
    /// Deleting a user-custom (<see cref="ShortcutOwner.UserCustom"/>) launcher shortcut.
    /// </summary>
    DeleteUserCustomShortcut = 5,

    /// <summary>
    /// Mutating machine-wide Scoop global (<c>--global</c> / <c>-g</c>) scope.
    /// </summary>
    GlobalScopeMutation = 6,

    /// <summary>
    /// Purging persisted Scoop application data (<c>--purge</c> / <c>-p</c>).
    /// </summary>
    PurgeAppData = 7,

    /// <summary>
    /// Bypassing Scoop manifest SHA-256 verification (<c>--skip-hash-check</c> / <c>-s</c>).
    /// </summary>
    SkipHashVerification = 8,
}

/// <summary>
/// Captures an official Scoop bucket directory whose Git <c>origin</c> URL passed headless authenticity checks.
/// </summary>
/// <param name="BucketName">Canonical official bucket identifier (<c>main</c>, <c>extras</c>, or <c>versions</c>).</param>
/// <param name="BucketDirectory">Validated local path to the bucket root directory.</param>
/// <param name="OriginUrl">Verified official Git remote URL.</param>
public sealed record HeadlessBucketVerification(
    string BucketName,
    string BucketDirectory,
    string OriginUrl);

/// <summary>
/// Authorized headless <c>app install</c> decision pinning the package to a verified official bucket.
/// </summary>
/// <param name="CanonicalPackageSpec">Qualified <c>&lt;bucket&gt;/&lt;app&gt;</c> specifier resolved for installation.</param>
/// <param name="VerifiedBucketName">Official bucket identifier validated on disk.</param>
/// <param name="VerifiedOriginUrl">Official GitHub <c>origin</c> remote URL observed in the bucket.</param>
public sealed record HeadlessAppInstallDecision(
    string CanonicalPackageSpec,
    string VerifiedBucketName,
    string VerifiedOriginUrl);

/// <summary>
/// Enforces WinRack's headless CLI security boundaries (<c>L0</c>–<c>L3</c>), verifies official Scoop bucket
/// Git <c>origin</c> provenance without spawning <c>git.exe</c>, blocks runtime Scoop installs,
/// and protects self-updates.
/// </summary>
public sealed class HeadlessPolicyGuard
{
    private static readonly string[] OfficialBucketOrder = ["main", "extras", "versions"];

    private static readonly FrozenDictionary<string, string> OfficialBucketRepositories =
        FrozenDictionary.ToFrozenDictionary(
            [
                new KeyValuePair<string, string>("main", "ScoopInstaller/Main"),
                new KeyValuePair<string, string>("extras", "ScoopInstaller/Extras"),
                new KeyValuePair<string, string>("versions", "ScoopInstaller/Versions"),
            ],
            StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ForbiddenInstallFlags = FrozenSet.ToFrozenSet(
        ["-g", "--global", "-p", "--purge", "-s", "--skip-hash-check"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ForbiddenUninstallFlags = FrozenSet.ToFrozenSet(
        ["-g", "--global", "-p", "--purge"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, HeadlessL3Operation> ForbiddenFlagOperations =
        FrozenDictionary.ToFrozenDictionary(
            [
                new KeyValuePair<string, HeadlessL3Operation>("-g", HeadlessL3Operation.GlobalScopeMutation),
                new KeyValuePair<string, HeadlessL3Operation>("--global", HeadlessL3Operation.GlobalScopeMutation),
                new KeyValuePair<string, HeadlessL3Operation>("-p", HeadlessL3Operation.PurgeAppData),
                new KeyValuePair<string, HeadlessL3Operation>("--purge", HeadlessL3Operation.PurgeAppData),
                new KeyValuePair<string, HeadlessL3Operation>("-s", HeadlessL3Operation.SkipHashVerification),
                new KeyValuePair<string, HeadlessL3Operation>("--skip-hash-check", HeadlessL3Operation.SkipHashVerification),
            ],
            StringComparer.OrdinalIgnoreCase);

    private readonly string? _currentExecutablePath;

    /// <summary>
    /// Initializes a new instance of <see cref="HeadlessPolicyGuard"/>.
    /// </summary>
    /// <param name="currentExecutablePath">
    /// Optional path of the running executable used for self-update detection; defaults to <see cref="Environment.ProcessPath"/>.
    /// </param>
    public HeadlessPolicyGuard(string? currentExecutablePath = null)
    {
        _currentExecutablePath = currentExecutablePath ?? Environment.ProcessPath;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="bucketName"/> is one of the 3 official
    /// headless-allowed Scoop buckets (<c>main</c>, <c>extras</c>, <c>versions</c>).
    /// </summary>
    /// <param name="bucketName">Candidate bucket name.</param>
    /// <returns><see langword="true"/> if listed in the official allowlist; otherwise <see langword="false"/>.</returns>
    public static bool IsOfficialBucketName(string? bucketName)
        => !string.IsNullOrWhiteSpace(bucketName) && OfficialBucketRepositories.ContainsKey(bucketName.Trim());

    /// <summary>
    /// Validates that <paramref name="originUrl"/> matches the official GitHub HTTPS remote URL
    /// for <paramref name="bucketName"/> under <c>https://github.com/ScoopInstaller/&lt;Repo&gt;</c>.
    /// </summary>
    /// <param name="bucketName">Bucket name (<c>main</c>, <c>extras</c>, or <c>versions</c>).</param>
    /// <param name="originUrl">Git <c>origin</c> URL read from <c>.git/config</c>.</param>
    /// <returns><see langword="true"/> if strictly official; otherwise <see langword="false"/>.</returns>
    public static bool IsOfficialBucketOriginUrl(string? bucketName, string? originUrl)
    {
        if (string.IsNullOrWhiteSpace(bucketName) ||
            string.IsNullOrWhiteSpace(originUrl) ||
            !OfficialBucketRepositories.TryGetValue(bucketName.Trim(), out var expectedRepo))
        {
            return false;
        }

        var trimmed = originUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        return string.Equals(path, $"/{expectedRepo}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that local bucket <paramref name="bucketName"/> belongs to the official Scoop allowlist
    /// AND its local <c>.git/config</c> <c>origin</c> remote matches the official <c>ScoopInstaller</c> repository.
    /// </summary>
    /// <param name="bucketName">Target Scoop bucket directory name.</param>
    /// <param name="roots">Resolved local Scoop roots.</param>
    /// <returns>Verified bucket details or <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.</returns>
    public static WinRackResult<HeadlessBucketVerification> VerifyOfficialBucketOrigin(
        string? bucketName,
        ScoopRootResolution roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var trimmedBucket = bucketName?.Trim() ?? string.Empty;
        if (!IsOfficialBucketName(trimmedBucket))
        {
            return BuildInteractiveGuiFailure<HeadlessBucketVerification>(
                HeadlessL3Operation.ThirdPartyBucket,
                $"Bucket '{trimmedBucket}' is outside the headless official bucket allowlist (main, extras, versions). Use the WinRack desktop UI to install from third-party buckets.");
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeUserRoot))
        {
            return WinRackResult.Fail<HeadlessBucketVerification>(
                WinRackErrorCode.ValidationFailed,
                "Scoop user root is missing or outside local drives.");
        }

        var bucketDir = Path.Combine(safeUserRoot, "buckets", trimmedBucket);
        var info = BucketFingerprintResolver.Resolve(bucketDir);
        if (info is null || !info.IsGitRepository || !IsOfficialBucketOriginUrl(trimmedBucket, info.OriginUrl))
        {
            return BuildInteractiveGuiFailure<HeadlessBucketVerification>(
                HeadlessL3Operation.ThirdPartyBucket,
                $"Bucket '{trimmedBucket}' failed local Git origin verification against official ScoopInstaller repositories. Use the WinRack desktop UI instead of headless CLI.");
        }

        return WinRackResult.Ok(new HeadlessBucketVerification(
            CanonicalBucketName(trimmedBucket),
            info.RootDirectory,
            info.OriginUrl!));
    }

    /// <summary>
    /// Validates a headless <c>winrack app install</c> request against forbidden flags, <c>vfox</c> runtime
    /// interception, official bucket names, and local <c>.git/config</c> origin verification.
    /// </summary>
    /// <param name="packageSpec">Package name or <c>&lt;bucket&gt;/&lt;app&gt;</c> specifier.</param>
    /// <param name="rawFlags">Optional CLI flags supplied to the install command.</param>
    /// <param name="roots">Resolved local Scoop roots.</param>
    /// <param name="catalog">Optional catalog snapshot aiding bucket lookup for unqualified package names.</param>
    /// <returns>Canonical install decision pinning the package to its verified official bucket, or policy failure.</returns>
    public static WinRackResult<HeadlessAppInstallDecision> EvaluateAppInstall(
        string? packageSpec,
        IReadOnlyList<string>? rawFlags,
        ScoopRootResolution roots,
        ScoopCatalogSnapshot? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var flagCheck = CheckForbiddenFlags(rawFlags, ForbiddenInstallFlags);
        if (flagCheck.TryGetFailure(out var flagFailure))
        {
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                flagFailure.Code,
                flagFailure.Detail,
                flagFailure.Parameters);
        }

        if (!ScoopCommandBuilder.IsValidPackageSpec(packageSpec))
        {
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                WinRackErrorCode.InvalidArguments,
                "Invalid Scoop package specifier for install.");
        }

        var trimmedSpec = packageSpec!.Trim();
        var runtimeCheck = PackageDomainClassifier.ValidateOperation(trimmedSpec, ScoopPackageOperation.Install);
        if (!runtimeCheck.TryGetSuccess(out var classification))
        {
            runtimeCheck.TryGetFailure(out var runtimeFailure);
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                runtimeFailure.Code,
                runtimeFailure.Detail,
                runtimeFailure.Parameters);
        }
        if (!string.IsNullOrEmpty(classification.BucketName))
        {
            var bucketCheck = VerifyOfficialBucketOrigin(classification.BucketName, roots);
            if (!bucketCheck.TryGetSuccess(out var verified))
            {
                bucketCheck.TryGetFailure(out var bucketFailure);
                return WinRackResult.Fail<HeadlessAppInstallDecision>(
                    bucketFailure.Code,
                    bucketFailure.Detail,
                    bucketFailure.Parameters);
            }

            return WinRackResult.Ok(new HeadlessAppInstallDecision(
                $"{verified.BucketName}/{classification.NormalizedPackageName}",
                verified.BucketName,
                verified.OriginUrl));
        }

        return ResolveUnqualifiedOfficialPackage(classification.NormalizedPackageName, roots, catalog);
    }

    /// <summary>
    /// Validates a headless <c>winrack app update</c> request, permitting runtime updates while enforcing
    /// forbidden-flag guards and the self-update external shell protection check.
    /// </summary>
    /// <param name="packageSpec">Target package specifier or <c>*</c>.</param>
    /// <param name="rawFlags">Optional CLI flags supplied to the update command.</param>
    /// <param name="roots">Resolved local Scoop roots.</param>
    /// <param name="currentExecutablePath">Optional running executable path override for testing.</param>
    /// <returns>Success when permitted or a structured policy/self-update failure.</returns>
    public WinRackResult EvaluateAppUpdate(
        string? packageSpec,
        IReadOnlyList<string>? rawFlags,
        ScoopRootResolution roots,
        string? currentExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var flagCheck = CheckForbiddenFlags(rawFlags, ForbiddenInstallFlags);
        if (flagCheck.IsFailure)
        {
            return flagCheck;
        }

        var isWildcardAllFlag = HasBulkUpdateFlag(rawFlags);
        var effectiveSpec = string.IsNullOrWhiteSpace(packageSpec) && isWildcardAllFlag
            ? "*"
            : packageSpec?.Trim();

        if (!ScoopCommandBuilder.IsValidPackageSpec(effectiveSpec, allowWildcard: true))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.InvalidArguments,
                "Invalid Scoop package specifier for update.");
        }

        var normalizedName = PackageDomainClassifier.Classify(effectiveSpec, ScoopPackageOperation.Update).NormalizedPackageName;
        var targetsSelf = isWildcardAllFlag ||
                          string.Equals(effectiveSpec, "*", StringComparison.Ordinal) ||
                          string.Equals(normalizedName, "winrack", StringComparison.OrdinalIgnoreCase);

        if (targetsSelf && IsExecutingInsideScoopWinRackDir(roots, currentExecutablePath ?? _currentExecutablePath))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.SelfUpdateRequiresExternalShell,
                "Cannot self-update WinRack while running inside Scoop's WinRack directory; close WinRack and run 'scoop update winrack' from an external shell.");
        }

        return WinRackResult.Ok();
    }

    /// <summary>
    /// Validates a headless <c>winrack app uninstall</c> request, explicitly allowing removal of conflicting runtimes
    /// while rejecting <c>--global</c> and <c>--purge</c> (<c>L3</c>).
    /// </summary>
    /// <param name="packageSpec">Installed Scoop package name.</param>
    /// <param name="rawFlags">Optional CLI flags supplied to the uninstall command.</param>
    /// <returns>Success when permitted or a structured validation/policy failure.</returns>
    public static WinRackResult EvaluateAppUninstall(
        string? packageSpec,
        IReadOnlyList<string>? rawFlags)
    {
        var flagCheck = CheckForbiddenFlags(rawFlags, ForbiddenUninstallFlags);
        if (flagCheck.IsFailure)
        {
            return flagCheck;
        }

        if (!ScoopCommandBuilder.IsValidBucketOrAppName(packageSpec))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.InvalidArguments,
                "Invalid Scoop application name for uninstall.");
        }

        return WinRackResult.Ok();
    }

    /// <summary>
    /// Validates whether a shortcut entry may be removed in headless mode. Only
    /// <see cref="ShortcutOwner.ScoopManaged"/> entries are removable via CLI; <see cref="ShortcutOwner.UserCustom"/>
    /// requires interactive GUI confirmation (<c>L3</c>).
    /// </summary>
    /// <param name="entry">Catalog shortcut entry targeted for deletion.</param>
    /// <returns>Success for Scoop-managed entries or <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.</returns>
    public static WinRackResult EvaluateShortcutRemoval(ShortcutEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return entry.Owner == ShortcutOwner.ScoopManaged
            ? WinRackResult.Ok()
            : RejectL3Operation(
                HeadlessL3Operation.DeleteUserCustomShortcut,
                $"Shortcut '{entry.Alias}' is user-custom and cannot be removed in headless CLI mode. Delete it from the WinRack Run page.");
    }

    /// <summary>
    /// Validates a headless <c>winrack sdk install &lt;sdk&gt;@&lt;exactVersion&gt;</c> invocation against
    /// explicit exact-version requirements and optional official <c>vfox</c> plugin allowlist.
    /// </summary>
    /// <param name="sdkName">Target <c>vfox</c> SDK plugin identifier.</param>
    /// <param name="exactVersion">Exact non-wildcard version string.</param>
    /// <param name="officialPlugins">Discovered official <c>vfox</c> plugin catalog, or explicitly <see langword="null"/> when unavailable (which fails closed).</param>
    /// <returns>Success when valid or structured argument/policy failure.</returns>
    public static WinRackResult EvaluateSdkInstall(
        string? sdkName,
        string? exactVersion,
        IReadOnlyList<VfoxPluginInfo>? officialPlugins)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.InvalidArguments,
                "Invalid vfox SDK identifier.");
        }

        if (!VfoxCommandRunner.TryValidateIdentifier(exactVersion, out var normalizedVersion) ||
            string.Equals(normalizedVersion, "latest", StringComparison.OrdinalIgnoreCase) ||
            normalizedVersion.Contains('*', StringComparison.Ordinal) ||
            normalizedVersion.Contains('@', StringComparison.Ordinal))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.InvalidArguments,
                "Headless 'winrack sdk install' requires an exact SDK version (<sdk>@<exactVersion>), not 'latest' or wildcards.");
        }

        if (officialPlugins is null)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Official vfox plugin index is unavailable; cannot verify SDK origin for headless install.");
        }

        if (!officialPlugins.Any(plugin => string.Equals(plugin.Name, normalizedSdk, StringComparison.OrdinalIgnoreCase)))
        {
            return RejectL3Operation(
                HeadlessL3Operation.ThirdPartyBucket,
                $"SDK plugin '{normalizedSdk}' is not present in the official vfox plugin index.");
        }

        return WinRackResult.Ok();
    }

    /// <summary>
    /// Rejects an explicit <c>L3</c> operation requested in headless mode with
    /// <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.
    /// </summary>
    /// <param name="operation">Named <c>L3</c> boundary that was triggered.</param>
    /// <param name="detail">Optional contextual error detail.</param>
    /// <returns>A failure result carrying <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.</returns>
    public static WinRackResult RejectL3Operation(HeadlessL3Operation operation, string? detail = null)
    {
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown L3 operation.");
        }

        var parameters = new Dictionary<string, string>(1, StringComparer.Ordinal)
        {
            ["operation"] = operation.ToString(),
        };

        return WinRackResult.Fail(
            WinRackErrorCode.RequiresInteractiveGui,
            detail ?? $"Operation '{operation}' requires the interactive WinRack desktop UI (L3 policy boundary).",
            parameters);
    }

    private static WinRackResult<HeadlessAppInstallDecision> ResolveUnqualifiedOfficialPackage(
        string packageName,
        ScoopRootResolution roots,
        ScoopCatalogSnapshot? catalog)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeUserRoot))
        {
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                WinRackErrorCode.ValidationFailed,
                "Scoop user root is missing or outside local drives.");
        }

        var bucketsRoot = Path.Combine(safeUserRoot, "buckets");
        string? failedOfficialBucket = null;
        WinRackFailure? failedOfficialFailure = null;

        foreach (var officialBucket in OfficialBucketOrder)
        {
            if (!BucketContainsManifest(bucketsRoot, officialBucket, packageName, catalog))
            {
                continue;
            }

            var verification = VerifyOfficialBucketOrigin(officialBucket, roots);
            if (verification.TryGetSuccess(out var verified))
            {
                return WinRackResult.Ok(new HeadlessAppInstallDecision(
                    $"{verified.BucketName}/{packageName}",
                    verified.BucketName,
                    verified.OriginUrl));
            }

            if (failedOfficialBucket is null && verification.TryGetFailure(out var failure))
            {
                failedOfficialBucket = officialBucket;
                failedOfficialFailure = failure;
            }
        }

        if (failedOfficialFailure is { } officialFailure)
        {
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                officialFailure.Code,
                officialFailure.Detail,
                officialFailure.Parameters);
        }

        var nonOfficialLookup = FindPackageInNonOfficialBucket(bucketsRoot, packageName);
        if (nonOfficialLookup.TryGetFailure(out var enumerationFailure))
        {
            return WinRackResult.Fail<HeadlessAppInstallDecision>(
                enumerationFailure.Code,
                enumerationFailure.Detail,
                enumerationFailure.Parameters);
        }

        if (nonOfficialLookup.TryGetSuccess(out var nonOfficialMatch) && nonOfficialMatch is not null)
        {
            return BuildInteractiveGuiFailure<HeadlessAppInstallDecision>(
                HeadlessL3Operation.ThirdPartyBucket,
                $"Package '{packageName}' was found only in third-party bucket '{nonOfficialMatch}'. Use the WinRack desktop UI to install from non-official buckets.");
        }

        return WinRackResult.Fail<HeadlessAppInstallDecision>(
            WinRackErrorCode.ValidationFailed,
            $"Package '{packageName}' was not found in any configured local Scoop bucket.");
    }

    private static bool BucketContainsManifest(
        string bucketsRoot,
        string bucketName,
        string packageName,
        ScoopCatalogSnapshot? catalog)
    {
        var bucketDir = Path.Combine(bucketsRoot, bucketName);
        if (!LocalPathGuard.TryNormalizeLocalPath(bucketDir, out var safeBucketDir) ||
            !Directory.Exists(safeBucketDir))
        {
            return false;
        }

        var nestedManifest = Path.Combine(safeBucketDir, "bucket", $"{packageName}.json");
        var rootManifest = Path.Combine(safeBucketDir, $"{packageName}.json");
        var existsOnDisk = File.Exists(nestedManifest) || File.Exists(rootManifest);
        if (!existsOnDisk)
        {
            return false;
        }

        // Catalog serves as an optimization hint when aligned; live disk manifest presence remains authoritative.
        _ = catalog;
        return true;
    }

    private static WinRackResult<string?> FindPackageInNonOfficialBucket(
        string bucketsRoot,
        string packageName)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(bucketsRoot, out var safeBucketsRoot) ||
            !Directory.Exists(safeBucketsRoot))
        {
            return WinRackResult.Ok<string?>(null);
        }

        try
        {
            foreach (var bucketDir in Directory.EnumerateDirectories(safeBucketsRoot))
            {
                var bucketName = Path.GetFileName(bucketDir);
                if (string.IsNullOrEmpty(bucketName) || IsOfficialBucketName(bucketName))
                {
                    continue;
                }

                if (BucketContainsManifest(safeBucketsRoot, bucketName, packageName, catalog: null))
                {
                    return WinRackResult.Ok<string?>(bucketName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return WinRackResult.Fail<string?>(
                WinRackErrorCode.GeneralError,
                $"Failed to enumerate local Scoop buckets under '{safeBucketsRoot}': {ex.Message}");
        }

        return WinRackResult.Ok<string?>(null);
    }

    private static WinRackResult CheckForbiddenFlags(
        IReadOnlyList<string>? rawFlags,
        FrozenSet<string> forbiddenFlags)
    {
        if (rawFlags is null || rawFlags.Count == 0)
        {
            return WinRackResult.Ok();
        }

        foreach (var flag in rawFlags)
        {
            if (string.IsNullOrWhiteSpace(flag))
            {
                continue;
            }

            var trimmed = flag.Trim();
            var separatorIndex = trimmed.IndexOfAny(['=', ':']);
            var baseToken = separatorIndex > 0 ? trimmed[..separatorIndex] : trimmed;
            if (!forbiddenFlags.Contains(baseToken))
            {
                continue;
            }

            var operation = ForbiddenFlagOperations.GetValueOrDefault(baseToken, HeadlessL3Operation.SkipHashVerification);

            return RejectL3Operation(
                operation,
                $"Flag '{baseToken}' is prohibited in headless CLI mode (L3 policy boundary). Use the WinRack desktop UI instead.");
        }

        return WinRackResult.Ok();
    }

    private static bool HasBulkUpdateFlag(IReadOnlyList<string>? rawFlags)
        => rawFlags is not null &&
           rawFlags.Any(flag =>
               string.Equals(flag?.Trim(), "-a", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(flag?.Trim(), "--all", StringComparison.OrdinalIgnoreCase));

    private static bool IsExecutingInsideScoopWinRackDir(
        ScoopRootResolution roots,
        string? currentExecutablePath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(currentExecutablePath, out var safeCurrentExe))
        {
            return false;
        }

        return IsUnderManagedWinRackDir(safeCurrentExe, roots.UserRoot) ||
               IsUnderManagedWinRackDir(safeCurrentExe, roots.GlobalRoot);
    }

    private static bool IsUnderManagedWinRackDir(string safeCurrentExe, string? rootDirectory)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(rootDirectory, out var safeRoot))
        {
            return false;
        }

        var winrackAppDir = Path.Combine(safeRoot, "apps", "winrack") + Path.DirectorySeparatorChar;
        return safeCurrentExe.StartsWith(winrackAppDir, StringComparison.OrdinalIgnoreCase);
    }

    private static WinRackResult<T> BuildInteractiveGuiFailure<T>(HeadlessL3Operation operation, string detail)
    {
        var parameters = new Dictionary<string, string>(1, StringComparer.Ordinal)
        {
            ["operation"] = operation.ToString(),
        };

        return WinRackResult.Fail<T>(WinRackErrorCode.RequiresInteractiveGui, detail, parameters);
    }

    private static string CanonicalBucketName(string bucketName)
    {
        if (string.Equals(bucketName, "main", StringComparison.OrdinalIgnoreCase))
        {
            return "main";
        }

        if (string.Equals(bucketName, "extras", StringComparison.OrdinalIgnoreCase))
        {
            return "extras";
        }

        return "versions";
    }
}
