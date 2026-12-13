using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Vfox.Models;

/// <summary>
/// Identifies where WinRack resolved <c>vfox</c>'s home directory (<c>config.yaml</c>, <c>cache/</c>, <c>sdks/</c>).
/// </summary>
public enum VfoxHomeSource
{
    /// <summary>
    /// No <c>vfox</c> home directory could be determined.
    /// </summary>
    None = 0,

    /// <summary>
    /// Resolved from <c>settings.json</c> <c>customVfoxHome</c>.
    /// </summary>
    CustomSettings = 1,

    /// <summary>
    /// Resolved from the <c>VFOX_HOME</c> environment variable.
    /// </summary>
    EnvironmentVariable = 2,

    /// <summary>
    /// Resolved from <c>%USERPROFILE%\.vfox</c>.
    /// </summary>
    DefaultDotVfox = 3,

    /// <summary>
    /// Resolved from the legacy <c>%USERPROFILE%\.version-fox</c> directory.
    /// </summary>
    LegacyDotVersionFox = 4,
}

/// <summary>
/// Identifies where WinRack located the <c>vfox.exe</c> executable.
/// </summary>
public enum VfoxExecutableSource
{
    /// <summary>
    /// No <c>vfox</c> executable was discovered.
    /// </summary>
    None = 0,

    /// <summary>
    /// Discovered inside the resolved custom <c>vfox</c> home directory.
    /// </summary>
    CustomVfoxHome = 1,

    /// <summary>
    /// Discovered under <c>&lt;ScoopRoot&gt;\apps\vfox\current\</c>.
    /// </summary>
    ScoopCurrent = 2,

    /// <summary>
    /// Discovered under <c>&lt;ScoopRoot&gt;\shims\</c>.
    /// </summary>
    ScoopShims = 3,

    /// <summary>
    /// Discovered on effective Windows <c>PATH</c>.
    /// </summary>
    Path = 4,
}

/// <summary>
/// Represents a parsed Semantic Version reported by <c>vfox --version</c>.
/// </summary>
/// <param name="Major">Major version component.</param>
/// <param name="Minor">Minor version component.</param>
/// <param name="Patch">Patch version component.</param>
/// <param name="PreRelease">Optional pre-release tag.</param>
public sealed partial record VfoxSemVer(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease = null) : IComparable<VfoxSemVer>
{
    /// <summary>
    /// Minimum <c>vfox</c> CLI version required by WinRack (<c>v1.1.0</c>).
    /// </summary>
    public static VfoxSemVer MinSupportedVersion { get; } = new(1, 1, 0);

    /// <summary>
    /// Gets a value indicating whether this version satisfies <see cref="MinSupportedVersion"/> (<c>&gt;= 1.1.0</c>).
    /// </summary>
    public bool IsSupported => CompareTo(MinSupportedVersion) >= 0;

    /// <summary>
    /// Attempts to parse a semantic version from <c>vfox --version</c> or raw version output.
    /// </summary>
    /// <param name="raw">Raw text containing a SemVer token (for example <c>vfox version 1.1.0</c>).</param>
    /// <param name="version">Parsed version when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if a semantic version was extracted; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string? raw, out VfoxSemVer? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var match = SemVerRegex().Match(raw);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var patch = 0;
        if (match.Groups[3].Success &&
            !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        var preRelease = match.Groups[4].Success && !string.IsNullOrWhiteSpace(match.Groups[4].Value)
            ? match.Groups[4].Value.Trim()
            : null;

        version = new VfoxSemVer(major, minor, patch, preRelease);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(VfoxSemVer? other)
    {
        if (other is null)
        {
            return 1;
        }

        var majorCmp = Major.CompareTo(other.Major);
        if (majorCmp != 0)
        {
            return majorCmp;
        }

        var minorCmp = Minor.CompareTo(other.Minor);
        if (minorCmp != 0)
        {
            return minorCmp;
        }

        var patchCmp = Patch.CompareTo(other.Patch);
        if (patchCmp != 0)
        {
            return patchCmp;
        }

        var leftStable = string.IsNullOrEmpty(PreRelease);
        var rightStable = string.IsNullOrEmpty(other.PreRelease);
        if (leftStable && rightStable)
        {
            return 0;
        }

        if (leftStable)
        {
            return 1;
        }

        if (rightStable)
        {
            return -1;
        }

        return ComparePreReleaseIdentifiers(PreRelease!, other.PreRelease!);
    }

    private static int ComparePreReleaseIdentifiers(string leftPreRelease, string rightPreRelease)
    {
        var leftParts = leftPreRelease.Split('.');
        var rightParts = rightPreRelease.Split('.');
        var commonCount = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < commonCount; i++)
        {
            var cmp = CompareSingleIdentifier(leftParts[i], rightParts[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int CompareSingleIdentifier(string left, string right)
    {
        var leftNumeric = IsAsciiDigitsOnly(left);
        var rightNumeric = IsAsciiDigitsOnly(right);

        if (leftNumeric && rightNumeric)
        {
            var leftNorm = TrimLeadingZeros(left);
            var rightNorm = TrimLeadingZeros(right);
            var lenCmp = leftNorm.Length.CompareTo(rightNorm.Length);
            return lenCmp != 0 ? lenCmp : string.Compare(leftNorm, rightNorm, StringComparison.Ordinal);
        }

        if (leftNumeric)
        {
            return -1;
        }

        if (rightNumeric)
        {
            return 1;
        }

        return string.Compare(left, right, StringComparison.Ordinal);
    }

    private static bool IsAsciiDigitsOnly(string value)
        => value.Length > 0 && value.All(static ch => char.IsAsciiDigit(ch));

    private static string TrimLeadingZeros(string digits)
    {
        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>
    /// Determines whether <paramref name="left"/> precedes <paramref name="right"/>.
    /// </summary>
    public static bool operator <(VfoxSemVer? left, VfoxSemVer? right)
        => Comparer<VfoxSemVer>.Default.Compare(left, right) < 0;

    /// <summary>
    /// Determines whether <paramref name="left"/> precedes or equals <paramref name="right"/>.
    /// </summary>
    public static bool operator <=(VfoxSemVer? left, VfoxSemVer? right)
        => Comparer<VfoxSemVer>.Default.Compare(left, right) <= 0;

    /// <summary>
    /// Determines whether <paramref name="left"/> follows <paramref name="right"/>.
    /// </summary>
    public static bool operator >(VfoxSemVer? left, VfoxSemVer? right)
        => Comparer<VfoxSemVer>.Default.Compare(left, right) > 0;

    /// <summary>
    /// Determines whether <paramref name="left"/> follows or equals <paramref name="right"/>.
    /// </summary>
    public static bool operator >=(VfoxSemVer? left, VfoxSemVer? right)
        => Comparer<VfoxSemVer>.Default.Compare(left, right) >= 0;

    /// <inheritdoc />
    public override string ToString()
        => string.IsNullOrEmpty(PreRelease)
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    [GeneratedRegex(
        @"(?:^|\s)[vV]?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?=$|\s)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex SemVerRegex();
}

/// <summary>
/// Resolved paths, version check outcome, and Scoop ownership status for the local <c>vfox</c> installation.
/// </summary>
/// <param name="VfoxHome">Resolved <c>vfox</c> configuration/cache root directory, or <see langword="null"/> if absent.</param>
/// <param name="HomeSource">How <paramref name="VfoxHome"/> was determined.</param>
/// <param name="HasBothDotVfoxAndLegacyHome">
/// <see langword="true"/> when both <c>.vfox</c> and legacy <c>.version-fox</c> directories exist; WinRack prefers <c>.vfox</c>
/// without relocating files.
/// </param>
/// <param name="ExecutablePath">Resolved local path to <c>vfox.exe</c>, or <see langword="null"/> if missing.</param>
/// <param name="ExecutableSource">How <paramref name="ExecutablePath"/> was discovered.</param>
/// <param name="Version">Parsed semantic version from <c>vfox --version</c>, or <see langword="null"/> if unprobed.</param>
/// <param name="IsVersionSupported"><see langword="true"/> when <paramref name="Version"/> is at least <c>1.1.0</c>.</param>
/// <param name="IsScoopManaged">
/// <see langword="true"/> when <c>vfox</c> is installed via Scoop (<c>&lt;ScoopRoot&gt;\apps\vfox\</c>), allowing WinRack
/// to offer self-upgrades cleanly.
/// </param>
/// <param name="ConfigFilePath">Expected path to upstream user <c>config.yaml</c> targeted by <c>vfox config</c>.</param>
/// <param name="SharedConfigFilePath">Optional path to shared <c>config.yaml</c> under <c>VFOX_HOME</c> when distinct from <paramref name="ConfigFilePath"/>.</param>
public sealed record VfoxEnvironmentInfo(
    string? VfoxHome,
    VfoxHomeSource HomeSource,
    bool HasBothDotVfoxAndLegacyHome,
    string? ExecutablePath,
    VfoxExecutableSource ExecutableSource,
    VfoxSemVer? Version,
    bool IsVersionSupported,
    bool IsScoopManaged,
    string? ConfigFilePath,
    string? SharedConfigFilePath = null);

/// <summary>
/// Represents a single installed SDK version reported by <c>vfox list</c>.
/// </summary>
/// <param name="SdkName">Normalized SDK identifier (for example <c>nodejs</c> or <c>java</c>).</param>
/// <param name="Version">Version string or link specifier.</param>
/// <param name="IsCurrentGlobal"><see langword="true"/> if currently active in global mode (<c>use -g</c>).</param>
/// <param name="IsLinkedExternal"><see langword="true"/> when marked as an externally linked SDK directory.</param>
/// <param name="RawLabel">Raw line label trimmed from CLI output.</param>
public sealed record VfoxSdkVersionInfo(
    string SdkName,
    string Version,
    bool IsCurrentGlobal,
    bool IsLinkedExternal = false,
    string? RawLabel = null);

/// <summary>
/// Represents a single installable remote SDK version parsed from <c>vfox search &lt;sdk&gt;</c>.
/// </summary>
/// <param name="Version">Exact installable version token passed to <c>vfox install</c>.</param>
/// <param name="Note">Optional parenthesized release note such as <c>LTS</c> or <c>stable</c>.</param>
/// <param name="Additions">Optional companion runtime metadata extracted from bracketed segments (for example <c>npm 11.21.3</c>).</param>
/// <param name="IsInstalled"><see langword="true"/> when <c>vfox search</c> or local inventory indicates this version is already installed.</param>
public sealed partial record VfoxRemoteVersionInfo(
    string Version,
    string? Note = null,
    IReadOnlyList<string>? Additions = null,
    bool IsInstalled = false)
{
    /// <summary>
    /// Gets a value indicating whether <see cref="Note"/> identifies an affirmative long-term support (<c>LTS</c>) release
    /// (excluding negated forms such as <c>non-LTS</c>).
    /// </summary>
    public bool IsLts => !string.IsNullOrWhiteSpace(Note) && AffirmativeLtsRegex().IsMatch(Note);

    [GeneratedRegex(
        @"(?<!\b(?:non|not)[-\s])\bLTS\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex AffirmativeLtsRegex();

    /// <summary>
    /// Gets a compact single-line summary of <see cref="Additions"/> joined by <c>" · "</c>, or <see cref="string.Empty"/> when absent.
    /// </summary>
    public string AdditionsDisplay => Additions is { Count: > 0 }
        ? string.Join(" · ", Additions)
        : string.Empty;

    /// <summary>
    /// Determines whether this remote version entry matches a case-insensitive filter query across
    /// <see cref="Version"/>, <see cref="Note"/>, and <see cref="Additions"/>.
    /// </summary>
    /// <param name="query">Filter query text.</param>
    /// <returns><see langword="true"/> when <paramref name="query"/> is empty or matches any metadata field.</returns>
    public bool MatchesQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var trimmed = query.Trim();
        if (Version.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(Note) &&
            Note.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Additions is { Count: > 0 } &&
               Additions.Any(addition => addition.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Groups all installed versions and active global selection for a single SDK plugin.
/// </summary>
/// <param name="SdkName">SDK identifier.</param>
/// <param name="ActiveGlobalVersion">Currently active global version, or <see langword="null"/> if none.</param>
/// <param name="Versions">Ordered installed versions for this SDK.</param>
public sealed record VfoxInstalledSdk(
    string SdkName,
    string? ActiveGlobalVersion,
    IReadOnlyList<VfoxSdkVersionInfo> Versions);

/// <summary>
/// Describes an available or installed <c>vfox</c> SDK plugin.
/// </summary>
/// <param name="Name">Plugin or SDK name (for example <c>java</c>, <c>python</c>, <c>go</c>).</param>
/// <param name="Category">Optional category metadata when provided by <c>vfox available</c>.</param>
/// <param name="SourceUrl">Optional upstream plugin repository URL.</param>
/// <param name="IsInstalled">Whether the plugin is already installed locally.</param>
public sealed record VfoxPluginInfo(
    string Name,
    string? Category = null,
    string? SourceUrl = null,
    bool IsInstalled = false);

/// <summary>
/// Maps a short user-defined <c>vfox</c> alias to its concrete installed SDK version.
/// </summary>
/// <param name="SdkName">SDK identifier.</param>
/// <param name="AliasName">Short alias name (for example <c>lts</c> or <c>work</c>).</param>
/// <param name="ResolvedVersion">Concrete semantic version target.</param>
public sealed record VfoxAliasEntry(
    string SdkName,
    string AliasName,
    string ResolvedVersion);

/// <summary>
/// Represents an unmanaged local SDK directory detected by <c>vfox link --detect</c>.
/// </summary>
/// <param name="SdkName">SDK identifier.</param>
/// <param name="DirectoryPath">Local installation root directory.</param>
/// <param name="DetectedVersion">Optional detected version string.</param>
public sealed record VfoxLinkCandidate(
    string SdkName,
    string DirectoryPath,
    string? DetectedVersion = null);

/// <summary>
/// Diagnostic severity reported by <c>vfox doctor --json</c>.
/// </summary>
public enum VfoxDoctorSeverity
{
    /// <summary>
    /// Diagnostic check passed cleanly.
    /// </summary>
    Ok = 0,

    /// <summary>
    /// Informational diagnostic observation.
    /// </summary>
    Info = 1,

    /// <summary>
    /// Non-blocking warning (for example <c>sdk.drift</c> or shadowed PATH executable).
    /// </summary>
    Warning = 2,

    /// <summary>
    /// Error requiring remediation.
    /// </summary>
    Error = 3,
}

/// <summary>
/// Single diagnostic finding parsed from <c>vfox doctor --json</c> (with text fallback support).
/// </summary>
/// <param name="Code">Diagnostic code identifier (for example <c>sdk.drift</c> or <c>path.shadowed</c>).</param>
/// <param name="Severity">Parsed severity classification.</param>
/// <param name="Message">Human-readable finding message.</param>
/// <param name="SdkName">Optional affected SDK identifier.</param>
/// <param name="Version">Optional affected SDK version.</param>
/// <param name="SuggestedAction">Optional remediation command or hint.</param>
/// <param name="IsSdkDrift">
/// <see langword="true"/> when <paramref name="Code"/> identifies in-place SDK content drift requiring
/// <c>vfox install --reinstall</c>.
/// </param>
/// <param name="RequiresAdopt">
/// <see langword="true"/> when an SDK predates receipt tracking and benefits from <c>vfox doctor --adopt</c>.
/// </param>
/// <param name="Ignored">
/// <see langword="true"/> when <c>vfox</c> reports this finding as muted via <c>diagnostics.ignore</c>.
/// </param>
public sealed record VfoxDoctorIssue(
    string Code,
    VfoxDoctorSeverity Severity,
    string Message,
    string? SdkName = null,
    string? Version = null,
    string? SuggestedAction = null,
    bool IsSdkDrift = false,
    bool RequiresAdopt = false,
    bool Ignored = false);

/// <summary>
/// Consolidated report produced by <c>vfox doctor --json</c>.
/// </summary>
/// <param name="Healthy"><see langword="true"/> when no warnings or errors were reported.</param>
/// <param name="Issues">Ordered list of diagnostic findings.</param>
/// <param name="RawOutput">ANSI-stripped raw CLI output for inspection or export.</param>
/// <param name="ParsedFromJson"><see langword="true"/> when JSON output parsed structurally; <see langword="false"/> on text fallback.</param>
public sealed record VfoxDoctorReport(
    bool Healthy,
    IReadOnlyList<VfoxDoctorIssue> Issues,
    string RawOutput,
    bool ParsedFromJson);

/// <summary>
/// Captures the exit status and environment broadcast result of a <c>vfox</c> CLI invocation.
/// </summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="StandardOutput">ANSI-stripped captured standard output.</param>
/// <param name="StandardError">ANSI-stripped captured standard error.</param>
/// <param name="EnvironmentBroadcastSucceeded">
/// <see langword="true"/> if a post-mutation <c>WM_SETTINGCHANGE</c> (<c>"Environment"</c>) broadcast succeeded.
/// </param>
/// <param name="SnapshotFinalized">
/// <see langword="true"/> when any post-change rollback snapshot succeeded or was not requested;
/// <see langword="false"/> when the CLI mutation succeeded on disk but <c>FinalizePostChangeStateAsync</c> failed.
/// </param>
/// <param name="PendingSnapshotId">
/// Retained pre-change snapshot identifier when <paramref name="SnapshotFinalized"/> is <see langword="false"/>.
/// </param>
public sealed record VfoxCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool EnvironmentBroadcastSucceeded = false,
    bool SnapshotFinalized = true,
    string? PendingSnapshotId = null);

/// <summary>
/// Configures how <c>vfox</c> orders SDK shims relative to existing system <c>PATH</c> entries (<c>path.mode</c>).
/// </summary>
public enum VfoxPathMode
{
    /// <summary>
    /// Default <c>v1.1.0</c> mode placing system <c>PATH</c> after <c>vfox</c> while preserving session-activated venvs.
    /// </summary>
    Baseline = 0,

    /// <summary>
    /// Preserves system paths found prior to the first <c>vfox</c> entry.
    /// </summary>
    Legacy = 1,

    /// <summary>
    /// Forces <c>vfox</c> managed SDK entries ahead of all conflicting entries.
    /// </summary>
    Aggressive = 2,
}

/// <summary>
/// Configures how <c>vfox</c> resolves legacy version files such as <c>.nvmrc</c> or <c>.node-version</c>.
/// </summary>
public enum VfoxLegacyVersionStrategy
{
    /// <summary>
    /// Match the highest locally installed compatible version (<c>latest_installed</c>).
    /// </summary>
    LatestInstalled = 0,

    /// <summary>
    /// Resolve the latest available upstream version (<c>latest_available</c>).
    /// </summary>
    LatestAvailable = 1,

    /// <summary>
    /// Use the exact version specified in the legacy file (<c>specified</c>).
    /// </summary>
    Specified = 2,
}

/// <summary>
/// Strongly-typed snapshot of <c>vfox</c> <c>config.yaml</c> settings.
/// </summary>
/// <param name="ConfigFilePath">Resolved path to <c>config.yaml</c>.</param>
/// <param name="ConfigFileExists"><see langword="true"/> when <c>config.yaml</c> exists on disk.</param>
/// <param name="StorageSdkPath">Configured <c>storage.sdkPath</c> override.</param>
/// <param name="ProxyEnable">Whether <c>proxy.enable</c> is active.</param>
/// <param name="ProxyUrl">Raw <c>proxy.url</c> read from <c>config.yaml</c>.</param>
/// <param name="PathMode">Configured <c>path.mode</c> strategy.</param>
/// <param name="PathPreserve">Configured <c>path.preserve</c> list.</param>
/// <param name="LegacyVersionFileEnable">Whether <c>legacyVersionFile.enable</c> is active.</param>
/// <param name="LegacyVersionFileStrategy">Configured <c>legacyVersionFile.strategy</c>.</param>
/// <param name="RegistryAddress">Configured plugin registry mirror address (<c>registry.address</c>).</param>
/// <param name="DiagnosticsIgnore">Ignored diagnostic codes listed under <c>diagnostics.ignore</c>.</param>
/// <param name="CacheAvailableHookDuration">Configured <c>cache.availableHookDuration</c> value (for example <c>24h</c>, <c>0</c>, or <c>-1</c>).</param>
/// <param name="GitignoreEnable">Whether <c>gitignore.enable</c> is active.</param>
/// <param name="DiagnosticsOnUse">Whether <c>diagnostics.onUse</c> lightweight shadowing checks are active.</param>
/// <param name="GithubBaseUrl">Optional custom <c>github.baseUrl</c> HTTPS mirror prefix.</param>
/// <param name="PluginHttpTimeout">Optional <c>plugin.http.timeout</c> Go duration override (for example <c>30s</c> or <c>0s</c>).</param>
/// <param name="PluginHttpDownloadTimeout">Optional <c>plugin.http.downloadTimeout</c> Go duration override (for example <c>5m</c> or <c>0s</c>).</param>
public sealed record VfoxConfigDocument(
    string? ConfigFilePath,
    bool ConfigFileExists,
    string? StorageSdkPath,
    bool ProxyEnable,
    string? ProxyUrl,
    VfoxPathMode PathMode,
    IReadOnlyList<string> PathPreserve,
    bool LegacyVersionFileEnable,
    VfoxLegacyVersionStrategy LegacyVersionFileStrategy,
    string? RegistryAddress,
    IReadOnlyList<string> DiagnosticsIgnore,
    string? CacheAvailableHookDuration = null,
    bool GitignoreEnable = false,
    bool DiagnosticsOnUse = false,
    string? GithubBaseUrl = null,
    string? PluginHttpTimeout = null,
    string? PluginHttpDownloadTimeout = null)
{
    /// <summary>
    /// Gets the proxy URL sanitized with <see cref="SensitiveDataRedactor.Redact(string?)"/> for safe display/logging.
    /// </summary>
    public string? RedactedProxyUrl
        => string.IsNullOrWhiteSpace(ProxyUrl) ? ProxyUrl : SensitiveDataRedactor.Redact(ProxyUrl);

    /// <summary>
    /// Returns a default <see cref="VfoxConfigDocument"/> matching <c>vfox v1.1.1</c> out-of-box defaults.
    /// </summary>
    /// <param name="configFilePath">Expected path to <c>config.yaml</c>.</param>
    /// <param name="configFileExists">Whether <c>config.yaml</c> is present on disk.</param>
    /// <returns>An initialized default document.</returns>
    public static VfoxConfigDocument CreateDefault(string? configFilePath, bool configFileExists = false)
        => new(
            ConfigFilePath: configFilePath,
            ConfigFileExists: configFileExists,
            StorageSdkPath: null,
            ProxyEnable: false,
            ProxyUrl: null,
            PathMode: VfoxPathMode.Baseline,
            PathPreserve: [],
            LegacyVersionFileEnable: true,
            LegacyVersionFileStrategy: VfoxLegacyVersionStrategy.LatestInstalled,
            RegistryAddress: null,
            DiagnosticsIgnore: [],
            CacheAvailableHookDuration: null,
            GitignoreEnable: false,
            DiagnosticsOnUse: false,
            GithubBaseUrl: null,
            PluginHttpTimeout: null,
            PluginHttpDownloadTimeout: null);
}

/// <summary>
/// Captures the commit outcome, snapshot finalization state, and refreshed configuration after a <c>config.yaml</c> write.
/// </summary>
/// <param name="Document">Refreshed configuration snapshot when post-commit reload succeeded; otherwise <see langword="null"/>.</param>
/// <param name="SnapshotFinalized">
/// <see langword="true"/> when any rollback snapshot succeeded or was not requested;
/// <see langword="false"/> when the configuration change committed on disk but post-change journal finalization failed.
/// </param>
/// <param name="PendingSnapshotId">
/// Retained pre-change snapshot identifier when <paramref name="SnapshotFinalized"/> is <see langword="false"/>.
/// </param>
/// <param name="ReloadFailure">
/// Structured failure encountered while reloading the merged configuration after a committed disk mutation.
/// </param>
public sealed record VfoxConfigMutationResult(
    VfoxConfigDocument? Document,
    bool SnapshotFinalized = true,
    string? PendingSnapshotId = null,
    WinRackFailure? ReloadFailure = null)
{
    /// <summary>
    /// Gets a value indicating whether the configuration mutation committed to disk.
    /// </summary>
    public bool Committed { get; } = true;
}

/// <summary>
/// Controls how <c>.vfox.toml</c> generation interacts with an existing project manifest.
/// </summary>
public enum VfoxTomlWriteMode
{
    /// <summary>
    /// Updates/inserts selected entries under <c>[tools]</c> via <c>Tomlyn</c> CST while preserving other sections and comments.
    /// </summary>
    IncrementalMerge = 0,

    /// <summary>
    /// Replaces the destination <c>.vfox.toml</c> cleanly with only the selected <c>[tools]</c> entries.
    /// </summary>
    FullOverwrite = 1,

    /// <summary>
    /// Creates a new <c>.vfox.toml</c> and fails with <see cref="WinRackErrorCode.ValidationFailed"/> under
    /// lock if the target manifest already exists.
    /// </summary>
    CreateNewOnly = 2,
}

/// <summary>
/// Pairs an SDK identifier with the user-selected installed version or alias to export to <c>.vfox.toml</c>.
/// </summary>
/// <param name="SdkName">SDK identifier (unique within one export batch).</param>
/// <param name="SelectedVersionOrAlias">Installed semantic version or short alias to resolve back to exact SemVer.</param>
public sealed record VfoxTomlSelection(
    string SdkName,
    string SelectedVersionOrAlias);

/// <summary>
/// Summarizes the persisted <c>.vfox.toml</c> output after alias inversion and atomic write.
/// </summary>
/// <param name="TargetFilePath">Full local path of the generated <c>.vfox.toml</c> file.</param>
/// <param name="WriteMode">Applied write mode.</param>
/// <param name="FileExistedBefore">Whether <c>.vfox.toml</c> previously existed at <paramref name="TargetFilePath"/>.</param>
/// <param name="ResolvedTools">Resolved SDK-to-exact-SemVer pairs written into <c>[tools]</c>.</param>
/// <param name="Content">Final TOML text written to disk.</param>
public sealed record VfoxTomlGenerationResult(
    string TargetFilePath,
    VfoxTomlWriteMode WriteMode,
    bool FileExistedBefore,
    IReadOnlyDictionary<string, string> ResolvedTools,
    string Content);

/// <summary>
/// Target shell families covered by <c>ShellHookSnippetProvider</c>.
/// </summary>
public enum ShellHookKind
{
    /// <summary>
    /// PowerShell 5.1 / 7+ (<c>Microsoft.PowerShell_profile.ps1</c>).
    /// </summary>
    PowerShell = 0,

    /// <summary>
    /// Git Bash / MSYS2 (<c>~/.bashrc</c>).
    /// </summary>
    GitBash = 1,

    /// <summary>
    /// Windows Command Prompt (<c>cmd.exe</c>), which lacks native hook activation.
    /// </summary>
    Cmd = 2,

    /// <summary>
    /// Nushell (<c>config.nu</c> using <c>vfox activate nu</c>).
    /// </summary>
    Nushell = 3,

    /// <summary>
    /// Windows Command Prompt with Clink (<c>%LOCALAPPDATA%\clink\clink_vfox.lua</c>).
    /// </summary>
    CmdClink = 4,
}

/// <summary>
/// Read-only shell hook activation guidance displayed in the UI for manual profile setup.
/// </summary>
/// <param name="Kind">Target shell family.</param>
/// <param name="ShellDisplayName">Display label identifying the shell.</param>
/// <param name="SupportsNativeHook"><see langword="true"/> when an interactive shell hook command is supported.</param>
/// <param name="SnippetCommand">Exact read-only activation command to copy, or <see langword="null"/> when unsupported.</param>
/// <param name="Notes">Supplementary guidance explaining profile placement or global-mode fallback.</param>
public sealed record ShellHookSnippet(
    ShellHookKind Kind,
    string ShellDisplayName,
    bool SupportsNativeHook,
    string? SnippetCommand,
    string? Notes);

internal sealed class VfoxDoctorJsonDocument
{
    public bool? Ok { get; set; }

    public bool? Healthy { get; set; }

    public List<VfoxDoctorJsonItem?>? Findings { get; set; }

    public List<VfoxDoctorJsonItem?>? Issues { get; set; }

    public List<VfoxDoctorJsonItem?>? Checks { get; set; }
}

internal sealed class VfoxDoctorJsonItem
{
    public string? Code { get; set; }

    public string? Id { get; set; }

    public string? Severity { get; set; }

    public string? Status { get; set; }

    public string? Level { get; set; }

    public string? Message { get; set; }

    public string? Summary { get; set; }

    public JsonElement? Detail { get; set; }

    public string? Sdk { get; set; }

    public string? SdkName { get; set; }

    public string? Tool { get; set; }

    public string? Version { get; set; }

    public List<string>? Hints { get; set; }

    public JsonElement? Fix { get; set; }

    public string? SuggestedAction { get; set; }

    public string? Suggestion { get; set; }

    public bool? Ignored { get; set; }
}

internal sealed class VfoxInfoJsonDocument
{
    public string? Home { get; set; }

    public string? Path { get; set; }

    public string? InstallPath { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(VfoxDoctorJsonDocument))]
[JsonSerializable(typeof(List<VfoxDoctorJsonItem?>))]
[JsonSerializable(typeof(VfoxInfoJsonDocument))]
internal sealed partial class VfoxJsonContext : JsonSerializerContext;
