using System.Collections.Frozen;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Execution;

/// <summary>
/// Validates Scoop CLI inputs and constructs injection-safe argument arrays and host paths
/// without shell interpolation or inline <c>-Command</c> scripts.
/// </summary>
public static partial class ScoopCommandBuilder
{
    private static readonly FrozenSet<string> ValidArchitectures =
        new[] { "64bit", "32bit", "arm64" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> PwshSelfLockVerbs =
        FrozenSet.ToFrozenSet(["update", "uninstall", "reset", "cleanup"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates a Scoop package specifier (<c>&lt;app&gt;</c> or <c>&lt;bucket&gt;/&lt;app&gt;</c>)
    /// and optionally allows <c>*</c> for bulk operations.
    /// </summary>
    /// <param name="packageSpec">Candidate package specifier.</param>
    /// <param name="allowWildcard">Whether <c>*</c> is accepted.</param>
    /// <returns><see langword="true"/> when valid; otherwise <see langword="false"/>.</returns>
    public static bool IsValidPackageSpec(string? packageSpec, bool allowWildcard = false)
    {
        if (string.IsNullOrWhiteSpace(packageSpec))
        {
            return false;
        }

        var trimmed = packageSpec.Trim();
        if (allowWildcard && string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return true;
        }

        return !trimmed.StartsWith('-') && PackageSpecRegex().IsMatch(trimmed);
    }

    /// <summary>
    /// Validates a Scoop bucket name or single application name token.
    /// </summary>
    /// <param name="name">Candidate bucket or app identifier.</param>
    /// <returns><see langword="true"/> when valid; otherwise <see langword="false"/>.</returns>
    public static bool IsValidBucketOrAppName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return !trimmed.StartsWith('-') && SimpleIdentifierRegex().IsMatch(trimmed);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop install</c>.
    /// </summary>
    /// <param name="packageSpec">Target package (<c>app</c> or <c>bucket/app</c>).</param>
    /// <param name="global">Whether to install in global scope (<c>--global</c>).</param>
    /// <param name="skipHashCheck">Whether to pass <c>--skip-hash-check</c>.</param>
    /// <param name="architecture">Optional explicit Scoop architecture (<c>64bit</c>, <c>32bit</c>, <c>arm64</c>).</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildInstallArgs(
        string packageSpec,
        bool global = false,
        bool skipHashCheck = false,
        string? architecture = null)
    {
        if (!IsValidPackageSpec(packageSpec))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop package specifier.");
        }

        var args = new List<string> { "install", packageSpec.Trim() };
        if (global)
        {
            args.Add("--global");
        }

        if (skipHashCheck)
        {
            args.Add("--skip-hash-check");
        }

        if (!string.IsNullOrWhiteSpace(architecture))
        {
            var trimmedArch = architecture.Trim();
            if (!ValidArchitectures.Contains(trimmedArch))
            {
                return WinRackResult.Fail<IReadOnlyList<string>>(
                    WinRackErrorCode.ValidationFailed,
                    $"Unsupported Scoop architecture '{trimmedArch}'.");
            }

            args.Add("--arch");
            args.Add(trimmedArch.ToLowerInvariant());
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop uninstall</c>.
    /// </summary>
    /// <param name="packageSpec">Installed app name or specifier.</param>
    /// <param name="global">Whether to target global scope (<c>--global</c>).</param>
    /// <param name="purge">Whether to remove persisted data (<c>--purge</c>).</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildUninstallArgs(
        string packageSpec,
        bool global = false,
        bool purge = false)
    {
        if (!IsValidBucketOrAppName(packageSpec))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop application name for uninstall.");
        }

        var args = new List<string> { "uninstall", packageSpec.Trim() };
        if (global)
        {
            args.Add("--global");
        }

        if (purge)
        {
            args.Add("--purge");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop update</c>.
    /// </summary>
    /// <param name="packageSpec">Optional package name or <c>*</c>.</param>
    /// <param name="global">Whether to pass <c>--global</c>.</param>
    /// <param name="updateAll">When <see langword="true"/>, targets <c>*</c> regardless of <paramref name="packageSpec"/>.</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildUpdateArgs(
        string? packageSpec = null,
        bool global = false,
        bool updateAll = false)
    {
        var args = new List<string> { "update" };
        if (updateAll)
        {
            args.Add("*");
        }
        else if (!string.IsNullOrWhiteSpace(packageSpec))
        {
            if (!IsValidPackageSpec(packageSpec, allowWildcard: true))
            {
                return WinRackResult.Fail<IReadOnlyList<string>>(
                    WinRackErrorCode.ValidationFailed,
                    "Invalid Scoop package specifier for update.");
            }

            args.Add(packageSpec.Trim());
        }

        if (global && args.Count > 1)
        {
            args.Add("--global");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop hold</c> or <c>scoop unhold</c>.
    /// </summary>
    /// <param name="appName">Target application name.</param>
    /// <param name="hold"><see langword="true"/> to hold updates; <see langword="false"/> to release hold.</param>
    /// <param name="global">Whether to apply in global scope (<c>--global</c>).</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildHoldArgs(
        string appName,
        bool hold,
        bool global = false)
    {
        if (!IsValidBucketOrAppName(appName))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop application name for hold toggle.");
        }

        var args = new List<string> { hold ? "hold" : "unhold", appName.Trim() };
        if (global)
        {
            args.Add("--global");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop reset &lt;app&gt;</c> to repair shims, Start Menu shortcuts,
    /// and PATH entries in favor of the target application.
    /// </summary>
    /// <remarks>
    /// Upstream Scoop <c>reset</c> does not accept a <c>--global</c> flag and automatically detects whether the
    /// named application is installed in user or global scope.
    /// </remarks>
    /// <param name="appName">Installed application name.</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildResetArgs(string appName)
    {
        if (!IsValidBucketOrAppName(appName))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop application name for reset.");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(["reset", appName.Trim()]);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop cleanup</c>.
    /// </summary>
    /// <param name="appName">Optional app name; defaults to <c>*</c>.</param>
    /// <param name="global">Whether to clean global scope (<c>--global</c>).</param>
    /// <param name="clearCache">Whether to remove old download cache files (<c>--cache</c>).</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildCleanupArgs(
        string? appName = null,
        bool global = false,
        bool clearCache = false)
    {
        var target = string.IsNullOrWhiteSpace(appName) ? "*" : appName.Trim();
        if (!string.Equals(target, "*", StringComparison.Ordinal) && !IsValidBucketOrAppName(target))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop application name for cleanup.");
        }

        var args = new List<string> { "cleanup", target };
        if (global)
        {
            args.Add("--global");
        }

        if (clearCache)
        {
            args.Add("--cache");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop bucket add</c>.
    /// </summary>
    /// <param name="bucketName">Bucket identifier.</param>
    /// <param name="remoteUrl">Optional explicit HTTP/HTTPS Git remote URL.</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildBucketAddArgs(
        string bucketName,
        string? remoteUrl = null)
    {
        if (!IsValidBucketOrAppName(bucketName))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop bucket name.");
        }

        var args = new List<string> { "bucket", "add", bucketName.Trim() };
        if (!string.IsNullOrWhiteSpace(remoteUrl))
        {
            var trimmedUrl = remoteUrl.Trim();
            if (trimmedUrl.StartsWith('-') ||
                trimmedUrl.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
                !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment))
            {
                return WinRackResult.Fail<IReadOnlyList<string>>(
                    WinRackErrorCode.ValidationFailed,
                    "Bucket remote URL must be a clean HTTP or HTTPS URI without embedded credentials, query parameters, or fragments.");
            }

            args.Add(uri.AbsoluteUri);
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    /// <summary>
    /// Builds validated arguments for <c>scoop bucket rm</c>.
    /// </summary>
    /// <param name="bucketName">Bucket identifier.</param>
    /// <returns>Discrete Scoop arguments or <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildBucketRemoveArgs(string bucketName)
    {
        if (!IsValidBucketOrAppName(bucketName))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid Scoop bucket name.");
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(["bucket", "rm", bucketName.Trim()]);
    }

    /// <summary>
    /// Builds discrete arguments for <c>scoop checkup</c>.
    /// </summary>
    /// <returns>Command arguments <c>["checkup"]</c>.</returns>
    public static IReadOnlyList<string> BuildCheckupArgs() => ["checkup"];

    /// <summary>
    /// Resolves the local <c>scoop.ps1</c> entrypoint beneath <paramref name="roots"/> after validating local drive paths.
    /// </summary>
    /// <param name="roots">Resolved Scoop installation roots.</param>
    /// <returns>Validated local path to <c>scoop.ps1</c>, or <see langword="null"/> if not installed.</returns>
    public static string? ResolveScoopScriptPath(ScoopRootResolution roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        if (!LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeUserRoot))
        {
            return null;
        }

        var coreScript = Path.Combine(safeUserRoot, "apps", "scoop", "current", "bin", "scoop.ps1");
        if (LocalPathGuard.IsSafeLocalPath(coreScript) && File.Exists(coreScript))
        {
            return coreScript;
        }

        var shimScript = Path.Combine(safeUserRoot, "shims", "scoop.ps1");
        return LocalPathGuard.IsSafeLocalPath(shimScript) && File.Exists(shimScript) ? shimScript : null;
    }

    /// <summary>
    /// Resolves the preferred PowerShell executable (<c>pwsh.exe</c> from local <c>PATH</c>,
    /// falling back to Windows PowerShell <c>powershell.exe</c> in <c>System32</c>).
    /// </summary>
    /// <param name="environmentReader">Optional environment reader for testing.</param>
    /// <returns>Validated local path to PowerShell executable, or <see langword="null"/> if unavailable.</returns>
    public static string? ResolvePowerShellExecutable(Func<string, string?>? environmentReader = null)
    {
        var reader = environmentReader ?? Environment.GetEnvironmentVariable;
        var pathValue = reader("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
                {
                    continue;
                }

                var pwshCandidate = Path.Combine(safeDir, "pwsh.exe");
                if (LocalPathGuard.IsSafeLocalPath(pwshCandidate) && File.Exists(pwshCandidate))
                {
                    return pwshCandidate;
                }
            }
        }

        return ResolveWindowsPowerShellExecutable();
    }

    /// <summary>
    /// Resolves the built-in Windows PowerShell executable (<c>System32\WindowsPowerShell\v1.0\powershell.exe</c>)
    /// after validating it against local drive boundaries.
    /// </summary>
    /// <param name="systemDirectoryOverride">Optional system directory override for testing.</param>
    /// <returns>Validated local path to <c>powershell.exe</c>, or <see langword="null"/> if unavailable.</returns>
    public static string? ResolveWindowsPowerShellExecutable(string? systemDirectoryOverride = null)
    {
        var systemDirectory = string.IsNullOrWhiteSpace(systemDirectoryOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.System)
            : systemDirectoryOverride;
        if (string.IsNullOrWhiteSpace(systemDirectory))
        {
            return null;
        }

        var winPs = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return LocalPathGuard.TryNormalizeLocalPath(winPs, out var safeWinPs) && File.Exists(safeWinPs)
            ? safeWinPs
            : null;
    }

    /// <summary>
    /// Determines whether executing <paramref name="scoopArguments"/> with <paramref name="resolvedPowerShellExecutable"/>
    /// risks self-locking a Scoop-managed <c>pwsh.exe</c> installation (for example <c>scoop update pwsh</c> or
    /// <c>scoop update *</c> while running under Scoop's own <c>pwsh.exe</c>).
    /// </summary>
    /// <param name="scoopArguments">Discrete Scoop CLI arguments.</param>
    /// <param name="roots">Resolved Scoop installation roots.</param>
    /// <param name="resolvedPowerShellExecutable">Candidate PowerShell host path resolved from <c>PATH</c>.</param>
    /// <returns><see langword="true"/> when execution should fall back to built-in Windows PowerShell.</returns>
    public static bool IsScoopManagedPwshTarget(
        IReadOnlyList<string> scoopArguments,
        ScoopRootResolution roots,
        string? resolvedPowerShellExecutable)
    {
        ArgumentNullException.ThrowIfNull(scoopArguments);
        ArgumentNullException.ThrowIfNull(roots);

        if (scoopArguments.Count == 0 ||
            !PwshSelfLockVerbs.Contains(scoopArguments[0]) ||
            !LocalPathGuard.TryNormalizeLocalPath(resolvedPowerShellExecutable, out var safeExe) ||
            !string.Equals(Path.GetFileName(safeExe), "pwsh.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsPathInsideRoot(safeExe, roots.UserRoot) &&
            !IsPathInsideRoot(safeExe, roots.GlobalRoot))
        {
            return false;
        }

        var isCleanupVerb = string.Equals(scoopArguments[0], "cleanup", StringComparison.OrdinalIgnoreCase);
        var sawNonFlagTarget = false;

        for (var i = 1; i < scoopArguments.Count; i++)
        {
            var token = scoopArguments[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (string.Equals(token, "*", StringComparison.Ordinal) ||
                string.Equals(token, "--all", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-a", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (token.StartsWith('-'))
            {
                continue;
            }

            sawNonFlagTarget = true;
            var slashIndex = token.LastIndexOf('/');
            var appName = slashIndex >= 0 ? token[(slashIndex + 1)..] : token;
            if (string.Equals(appName, "pwsh", StringComparison.OrdinalIgnoreCase) ||
                appName.StartsWith("pwsh-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return isCleanupVerb && !sawNonFlagTarget;
    }

    private static bool IsPathInsideRoot(string safePath, string? rootDirectory)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(rootDirectory, out var safeRoot))
        {
            return false;
        }

        var prefix = safeRoot.EndsWith(Path.DirectorySeparatorChar)
            ? safeRoot
            : safeRoot + Path.DirectorySeparatorChar;
        return safePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds discrete non-interactive PowerShell <c>-File</c> invocation arguments for <paramref name="scoopScriptPath"/>.
    /// </summary>
    /// <param name="scoopScriptPath">Validated local path to <c>scoop.ps1</c>.</param>
    /// <param name="scoopArguments">Discrete Scoop subcommand arguments.</param>
    /// <returns>Complete PowerShell argument list or validation failure.</returns>
    public static WinRackResult<IReadOnlyList<string>> BuildPowerShellFileArguments(
        string scoopScriptPath,
        IReadOnlyList<string> scoopArguments)
    {
        ArgumentNullException.ThrowIfNull(scoopArguments);

        if (!LocalPathGuard.TryNormalizeLocalPath(scoopScriptPath, out var safeScriptPath))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Scoop script path must resolve to a valid local drive path.");
        }

        if (scoopArguments.Count == 0)
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "At least one Scoop argument token is required.");
        }

        var args = new List<string>(6 + scoopArguments.Count)
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            safeScriptPath,
        };

        foreach (var token in scoopArguments)
        {
            if (string.IsNullOrWhiteSpace(token) ||
                token.IndexOfAny(['\0', '\r', '\n']) >= 0)
            {
                return WinRackResult.Fail<IReadOnlyList<string>>(
                    WinRackErrorCode.ValidationFailed,
                    "Scoop command argument cannot be empty or contain control newlines.");
            }

            args.Add(token);
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(args);
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}(?:/[A-Za-z0-9][A-Za-z0-9._+-]{0,63})?$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageSpecRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleIdentifierRegex();
}
