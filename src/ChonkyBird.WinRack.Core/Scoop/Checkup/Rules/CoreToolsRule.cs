using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// System health rule checking availability of core Scoop dependencies (<c>git</c>, <c>7zip</c>, <c>lessmsi</c>,
/// <c>aria2</c>, <c>innounp</c>, <c>dark</c>) and write access to <c>&lt;ScoopRoot&gt;\cache</c>.
/// </summary>
public sealed class CoreToolsRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>health.core-tools</c>).
    /// </summary>
    public const string CanonicalRuleId = "health.core-tools";

    private static readonly string[] ScoopCoreApps = ["git", "7zip", "lessmsi", "aria2", "innounp", "dark"];

    private readonly Func<string, string?> _environmentReader;

    /// <summary>
    /// Initializes a new <see cref="CoreToolsRule"/>.
    /// </summary>
    /// <param name="environmentReader">Optional environment reader for testing <c>PATH</c> probing.</param>
    public CoreToolsRule(Func<string, string?>? environmentReader = null)
    {
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.SystemHealth;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var hasGitOnPath = IsCommandOnLocalPath("git.exe");
        if (context.Roots is null || !context.Roots.UserRootExists)
        {
            var preInstallSeverity = hasGitOnPath ? CheckupSeverity.Info : CheckupSeverity.Warning;
            var preInstallMsg = hasGitOnPath
                ? "Git is available on PATH; Scoop is not installed yet."
                : "Scoop is not installed and git.exe was not found on PATH.";
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Core Scoop Tools & Cache Directory",
                preInstallMsg,
                preInstallSeverity,
                RequiresElevation,
                CanAutoFix: false));
        }

        var missing = new List<string>();
        foreach (var tool in ScoopCoreApps)
        {
            if (string.Equals(tool, "git", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasGitOnPath && !CheckupRuleHelpers.HasActiveApp(context.InstalledApps, "git"))
                {
                    missing.Add(tool);
                }

                continue;
            }

            if (!CheckupRuleHelpers.HasActiveApp(context.InstalledApps, tool))
            {
                missing.Add(tool);
            }
        }

        var cacheWritable = ProbeCacheDirectoryWritable(context.Roots.UserRoot, out var cacheError);
        if (!cacheWritable)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Core Scoop Tools & Cache Directory",
                $"Scoop cache directory is not writable or appears locked: {cacheError}",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Ensure no external scoop process or antivirus lock blocks writes to <ScoopRoot>\\cache."));
        }

        if (missing.Count == 0)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Core Scoop Tools & Cache Directory",
                "All core tools (git, 7zip, lessmsi, aria2, innounp, dark) and cache directory are healthy.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        var hasGit = !missing.Contains("git", StringComparer.OrdinalIgnoreCase);
        var severity = hasGit ? CheckupSeverity.Warning : CheckupSeverity.Error;

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Core Scoop Tools & Cache Directory",
            $"Missing core tools: {string.Join(", ", missing)}.",
            severity,
            RequiresElevation,
            CanAutoFix: false,
            RemediationHint: hasGit
                ? "Apply the aria2 and extract-tools baseline rules to install missing helpers."
                : "Install Git (main/git) first; Scoop buckets and updates depend on git.exe."));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail(
            WinRackErrorCode.ValidationFailed,
            "CoreToolsRule is diagnostic-only; apply baseline rules to install missing helpers."));

    private bool IsCommandOnLocalPath(string fileName)
    {
        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return false;
        }

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, fileName);
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ProbeCacheDirectoryWritable(string? scoopUserRoot, out string? errorDetail)
    {
        errorDetail = null;
        if (!LocalPathGuard.TryNormalizeLocalPath(scoopUserRoot, out var safeRoot))
        {
            errorDetail = "User root path failed local validation.";
            return false;
        }

        var cacheDir = Path.Combine(safeRoot, "cache");
        if (!LocalPathGuard.IsSafeLocalPath(cacheDir))
        {
            errorDetail = "Cache path failed local validation.";
            return false;
        }

        if (File.Exists(cacheDir))
        {
            errorDetail = "A regular file occupies the Scoop cache directory path.";
            return false;
        }

        if (!Directory.Exists(cacheDir))
        {
            errorDetail = "Scoop cache directory does not exist yet (will be created on first download).";
            return false;
        }

        var probeFile = Path.Combine(cacheDir, $".winrack-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                probeFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            errorDetail = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probeFile))
                {
                    File.Delete(probeFile);
                }
            }
            catch (IOException)
            {
                // Ignore best-effort cleanup on already-closed DeleteOnClose probe.
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore best-effort cleanup.
            }
        }
    }
}
