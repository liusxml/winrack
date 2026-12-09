using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Routing;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Diagnostics;

/// <summary>
/// Categorizes an effective <c>PATH</c> directory by domain ownership.
/// </summary>
public enum PathEntryOrigin
{
    /// <summary>
    /// Standard Windows system or user directory outside WinRack-managed roots.
    /// </summary>
    SystemOrUser = 0,

    /// <summary>
    /// WinRack's <c>&lt;WinRackHome&gt;\run</c> directory hosting <c>Win + R</c> shortcuts.
    /// </summary>
    WinRackRun = 1,

    /// <summary>
    /// Scoop user or global <c>shims</c> directory.
    /// </summary>
    ScoopShims = 2,

    /// <summary>
    /// <c>vfox</c> managed shims or SDK binary directory.
    /// </summary>
    VfoxManaged = 3,
}

/// <summary>
/// Represents a deduplicated, local-validated directory in effective Windows <c>PATH</c> order.
/// </summary>
/// <param name="OrderIndex">Zero-based resolution priority index along <c>PATH</c>.</param>
/// <param name="DirectoryPath">Normalized local directory path.</param>
/// <param name="Origin">Classified domain origin of the directory.</param>
/// <param name="Exists">Whether the directory currently exists on disk.</param>
public sealed record EffectivePathDirectory(
    int OrderIndex,
    string DirectoryPath,
    PathEntryOrigin Origin,
    bool Exists);

/// <summary>
/// Represents a single executable or shortcut candidate discovered along effective <c>PATH</c>.
/// </summary>
/// <param name="CommandName">Normalized command stem without extension.</param>
/// <param name="FilePath">Full local path to the discovered binary or shortcut.</param>
/// <param name="DirectoryPath">Parent <c>PATH</c> directory containing <paramref name="FilePath"/>.</param>
/// <param name="Origin">Classified origin of <paramref name="DirectoryPath"/>.</param>
/// <param name="PathOrderIndex">Zero-based <c>PATH</c> precedence index (lowest index wins resolution).</param>
public sealed record PathExecutableCandidate(
    string CommandName,
    string FilePath,
    string DirectoryPath,
    PathEntryOrigin Origin,
    int PathOrderIndex);

/// <summary>
/// Describes a command shadowed across two or more distinct entries along effective Windows <c>PATH</c>.
/// </summary>
/// <param name="CommandName">Normalized command name experiencing shadowing.</param>
/// <param name="WinningEntry">First matching executable on <c>PATH</c> that Windows resolves by default.</param>
/// <param name="ShadowedEntries">Subsequent executable matches hidden behind <paramref name="WinningEntry"/>.</param>
/// <param name="InvolvesVfox">Whether any match originates from <c>vfox</c>.</param>
/// <param name="InvolvesScoop">Whether any match originates from Scoop shims.</param>
/// <param name="InvolvesWinRackRun">Whether any match originates from <c>&lt;WinRackHome&gt;\run</c>.</param>
/// <param name="IsIgnoredByVfox">Whether <c>vfox doctor --json</c> reports this SDK shadow warning as muted via <c>diagnostics.ignore</c>.</param>
/// <param name="Summary">Human-readable conflict summary.</param>
public sealed record PathShadowConflict(
    string CommandName,
    PathExecutableCandidate WinningEntry,
    IReadOnlyList<PathExecutableCandidate> ShadowedEntries,
    bool InvolvesVfox,
    bool InvolvesScoop,
    bool InvolvesWinRackRun,
    bool IsIgnoredByVfox,
    string Summary);

/// <summary>
/// Consolidated read-only <c>PATH</c> shadow conflict analysis merged with <c>vfox doctor --json</c>.
/// </summary>
/// <param name="AnalyzedAtUtc">UTC timestamp when analysis completed.</param>
/// <param name="EffectivePathEntries">Ordered effective local <c>PATH</c> directories inspected.</param>
/// <param name="Conflicts">Detected executable shadow conflicts across managed and external tools.</param>
/// <param name="VfoxDoctorReport">Optional parsed <c>vfox doctor --json</c> report when available.</param>
/// <param name="VfoxDoctorIssues">Flattened diagnostic issues returned by <c>vfox doctor --json</c>.</param>
/// <param name="VfoxUnavailableReason">Diagnostic explanation if <c>vfox doctor</c> could not be queried.</param>
public sealed record PathConflictAnalysisReport(
    DateTimeOffset AnalyzedAtUtc,
    IReadOnlyList<EffectivePathDirectory> EffectivePathEntries,
    IReadOnlyList<PathShadowConflict> Conflicts,
    VfoxDoctorReport? VfoxDoctorReport,
    IReadOnlyList<VfoxDoctorIssue> VfoxDoctorIssues,
    string? VfoxUnavailableReason);

/// <summary>
/// Performs read-only executable shadowing diagnostics across effective Registry <c>PATH</c> order
/// and merges findings with <c>vfox doctor --json</c>.
/// </summary>
public interface IPathConflictAnalyzer
{
    /// <summary>
    /// Scans effective Windows <c>PATH</c> directories in resolution order for shadowed commands
    /// and merges results with read-only <c>vfox doctor --json</c> diagnostics.
    /// </summary>
    /// <param name="additionalCommands">Optional extra command names to check across <c>PATH</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Consolidated analysis report or structured cancellation error.</returns>
    ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(
        IReadOnlyCollection<string>? additionalCommands = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default read-only implementation of <see cref="IPathConflictAnalyzer"/> that never acquires cross-process write locks.
/// </summary>
public sealed class PathConflictAnalyzer : IPathConflictAnalyzer
{
    private static readonly string[] DefaultExecutableExtensions =
    [
        ".EXE",
        ".CMD",
        ".BAT",
        ".COM",
        ".MSC",
        ".LNK",
        ".URL",
    ];

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IFreshEnvironmentProvider _freshEnvironmentProvider;
    private readonly IVfoxService? _vfoxService;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IReadOnlyDictionary<string, string>>? _environmentOverride;

    /// <summary>
    /// Initializes a new instance of <see cref="PathConflictAnalyzer"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack managed path provider.</param>
    /// <param name="scoopPathResolver">Scoop user/global root resolver.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> home and executable resolver.</param>
    /// <param name="freshEnvironmentProvider">Fresh Windows Registry environment provider.</param>
    /// <param name="vfoxService">Optional <c>vfox</c> domain service supplying <c>vfox doctor --json</c>.</param>
    /// <param name="settingsStore">Optional settings store supplying custom Scoop/<c>vfox</c> roots.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="environmentOverride">Optional deterministic environment override for isolated testing.</param>
    public PathConflictAnalyzer(
        IWinRackPathProvider pathProvider,
        IScoopPathResolver scoopPathResolver,
        IVfoxPathResolver vfoxPathResolver,
        IFreshEnvironmentProvider freshEnvironmentProvider,
        IVfoxService? vfoxService = null,
        WinRackSettingsStore? settingsStore = null,
        TimeProvider? timeProvider = null,
        Func<IReadOnlyDictionary<string, string>>? environmentOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(freshEnvironmentProvider);

        _pathProvider = pathProvider;
        _scoopPathResolver = scoopPathResolver;
        _vfoxPathResolver = vfoxPathResolver;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _vfoxService = vfoxService;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentOverride = environmentOverride;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(
        IReadOnlyCollection<string>? additionalCommands = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<PathConflictAnalysisReport>(
                WinRackErrorCode.Cancelled,
                "PATH conflict analysis was cancelled.");
        }

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var scoopResult = _scoopPathResolver.Resolve(settings);
        ScoopRootResolution? scoopRoots = null;
        if (scoopResult.TryGetSuccess(out var resolvedRoots))
        {
            scoopRoots = resolvedRoots;
        }

        var vfoxResult = _vfoxPathResolver.ResolvePaths(settings);
        VfoxEnvironmentInfo? vfoxEnv = null;
        if (vfoxResult.TryGetSuccess(out var resolvedVfox))
        {
            vfoxEnv = resolvedVfox;
        }

        var env = _environmentOverride is not null
            ? _environmentOverride()
            : _freshEnvironmentProvider.GetFreshEnvironment();

        var effectivePathDirs = BuildEffectivePathDirectories(env, _pathProvider.RunDirectory, scoopRoots, vfoxEnv);
        var extensions = BuildSearchExtensions(TryGetEnvValue(env, "PATHEXT", out var rawPathExt) ? rawPathExt : null);

        var (doctorReport, vfoxIssues, vfoxUnavailableReason) =
            await TryRunVfoxDoctorAsync(vfoxEnv, cancellationToken).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<PathConflictAnalysisReport>(
                WinRackErrorCode.Cancelled,
                "PATH conflict analysis was cancelled.");
        }

        var candidateCommands = CollectCandidateCommands(
            effectivePathDirs,
            extensions,
            additionalCommands,
            vfoxIssues);

        var conflicts = DetectShadowConflicts(effectivePathDirs, candidateCommands, extensions, vfoxIssues);

        return WinRackResult.Ok(new PathConflictAnalysisReport(
            _timeProvider.GetUtcNow(),
            effectivePathDirs,
            conflicts,
            doctorReport,
            vfoxIssues,
            vfoxUnavailableReason));
    }

    private async ValueTask<WinRackSettings?> TryLoadSettingsReadOnlyAsync(CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return null;
        }

        var loadResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        return loadResult.TryGetSuccess(out var loaded) ? loaded.Settings : null;
    }

    private async ValueTask<(VfoxDoctorReport? Report, IReadOnlyList<VfoxDoctorIssue> Issues, string? UnavailableReason)> TryRunVfoxDoctorAsync(
        VfoxEnvironmentInfo? vfoxEnv,
        CancellationToken cancellationToken)
    {
        if (_vfoxService is null)
        {
            return (null, [], "vfox service is not configured.");
        }

        var doctorResult = await _vfoxService.RunDoctorAsync(cancellationToken).ConfigureAwait(false);
        if (doctorResult.TryGetSuccess(out var report))
        {
            return (report, report.Issues, null);
        }

        doctorResult.TryGetFailure(out var failure);
        return (
            null,
            [],
            failure.Detail ?? (vfoxEnv is not null && string.IsNullOrEmpty(vfoxEnv.ExecutablePath)
                ? "vfox executable is not installed."
                : failure.Code.ToCodeString()));
    }

    private static List<EffectivePathDirectory> BuildEffectivePathDirectories(
        IReadOnlyDictionary<string, string> env,
        string runDirectory,
        ScoopRootResolution? scoopRoots,
        VfoxEnvironmentInfo? vfoxEnv)
    {
        if (!TryGetEnvValue(env, "PATH", out var rawPath) || string.IsNullOrWhiteSpace(rawPath))
        {
            return [];
        }

        var normalizedRunDir = NormalizeDirOrNull(runDirectory);
        var normalizedUserShims = scoopRoots is not null && !string.IsNullOrWhiteSpace(scoopRoots.UserRoot)
            ? NormalizeDirOrNull(Path.Combine(scoopRoots.UserRoot, "shims"))
            : null;
        var normalizedGlobalShims = scoopRoots is not null && !string.IsNullOrWhiteSpace(scoopRoots.GlobalRoot)
            ? NormalizeDirOrNull(Path.Combine(scoopRoots.GlobalRoot, "shims"))
            : null;
        var normalizedVfoxHome = vfoxEnv is not null && !string.IsNullOrWhiteSpace(vfoxEnv.VfoxHome)
            ? NormalizeDirOrNull(vfoxEnv.VfoxHome)
            : null;

        var directories = new List<EffectivePathDirectory>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawSegment in rawPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var expanded = ExpandKnownEnvironmentTokens(rawSegment, env);
            if (!LocalPathGuard.TryNormalizeLocalPath(expanded, out var localDir))
            {
                continue;
            }

            var compareKey = NormalizeDirForCompare(localDir);
            if (!seen.Add(compareKey))
            {
                continue;
            }

            var origin = ClassifyPathOrigin(
                compareKey,
                normalizedRunDir,
                normalizedUserShims,
                normalizedGlobalShims,
                normalizedVfoxHome);

            directories.Add(new EffectivePathDirectory(
                directories.Count,
                compareKey,
                origin,
                Directory.Exists(compareKey)));
        }

        return directories;
    }

    private static PathEntryOrigin ClassifyPathOrigin(
        string compareDir,
        string? normalizedRunDir,
        string? normalizedUserShims,
        string? normalizedGlobalShims,
        string? normalizedVfoxHome)
    {
        if (normalizedRunDir is not null &&
            string.Equals(compareDir, normalizedRunDir, StringComparison.OrdinalIgnoreCase))
        {
            return PathEntryOrigin.WinRackRun;
        }

        if ((normalizedUserShims is not null && string.Equals(compareDir, normalizedUserShims, StringComparison.OrdinalIgnoreCase)) ||
            (normalizedGlobalShims is not null && string.Equals(compareDir, normalizedGlobalShims, StringComparison.OrdinalIgnoreCase)))
        {
            return PathEntryOrigin.ScoopShims;
        }

        if (normalizedVfoxHome is not null &&
            (string.Equals(compareDir, normalizedVfoxHome, StringComparison.OrdinalIgnoreCase) ||
             compareDir.StartsWith(normalizedVfoxHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            return PathEntryOrigin.VfoxManaged;
        }

        return PathEntryOrigin.SystemOrUser;
    }

    private static List<string> CollectCandidateCommands(
        IReadOnlyList<EffectivePathDirectory> effectivePathDirs,
        IReadOnlyList<string> extensions,
        IReadOnlyCollection<string>? additionalCommands,
        IReadOnlyList<VfoxDoctorIssue> vfoxIssues)
    {
        var extensionSet = FrozenSet.ToFrozenSet(extensions, StringComparer.OrdinalIgnoreCase);
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in effectivePathDirs)
        {
            if (!dir.Exists || dir.Origin == PathEntryOrigin.SystemOrUser)
            {
                continue;
            }

            EnumerateCommandStems(dir.DirectoryPath, extensionSet, stems);
        }

        if (additionalCommands is not null)
        {
            foreach (var command in additionalCommands.Where(static c => !string.IsNullOrWhiteSpace(c)))
            {
                var trimmed = command.Trim();
                var stem = Path.HasExtension(trimmed) ? Path.GetFileNameWithoutExtension(trimmed) : trimmed;
                if (!string.IsNullOrEmpty(stem))
                {
                    stems.Add(stem);
                }
            }
        }

        foreach (var sdkName in vfoxIssues
            .Select(static issue => issue.SdkName?.Trim())
            .Where(static sdk => !string.IsNullOrEmpty(sdk)))
        {
            stems.Add(sdkName!);
        }

        List<string> sorted = [.. stems];
        sorted.Sort(StringComparer.OrdinalIgnoreCase);
        return sorted;
    }

    private static void EnumerateCommandStems(
        string directoryPath,
        FrozenSet<string> allowedExtensions,
        HashSet<string> targetStems)
    {
        try
        {
            foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly))
            {
                var ext = Path.GetExtension(filePath);
                if (string.IsNullOrEmpty(ext) || !allowedExtensions.Contains(ext))
                {
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(filePath);
                if (!string.IsNullOrEmpty(stem))
                {
                    targetStems.Add(stem);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable directories during read-only diagnostic probing.
        }
    }

    private static List<PathShadowConflict> DetectShadowConflicts(
        IReadOnlyList<EffectivePathDirectory> effectivePathDirs,
        IReadOnlyList<string> candidateCommands,
        IReadOnlyList<string> extensions,
        IReadOnlyList<VfoxDoctorIssue> vfoxIssues)
    {
        var conflicts = new List<PathShadowConflict>();

        foreach (var command in candidateCommands)
        {
            var matches = FindCommandMatchesAcrossPath(effectivePathDirs, command, extensions);
            if (matches.Count < 2)
            {
                continue;
            }

            var winning = matches[0];
            var shadowed = matches.Skip(1).ToArray();
            var involvesVfox = matches.Any(static m => m.Origin == PathEntryOrigin.VfoxManaged);
            var involvesScoop = matches.Any(static m => m.Origin == PathEntryOrigin.ScoopShims);
            var involvesWinRackRun = matches.Any(static m => m.Origin == PathEntryOrigin.WinRackRun);
            var isIgnoredByVfox = IsCommandShadowIgnoredByVfox(command, vfoxIssues);

            var summary = $"Command '{command}' resolves first to '{winning.FilePath}' ({winning.Origin}), shadowing {shadowed.Length} additional candidate(s).";
            conflicts.Add(new PathShadowConflict(
                command,
                winning,
                shadowed,
                involvesVfox,
                involvesScoop,
                involvesWinRackRun,
                isIgnoredByVfox,
                summary));
        }

        return conflicts;
    }

    private static List<PathExecutableCandidate> FindCommandMatchesAcrossPath(
        IReadOnlyList<EffectivePathDirectory> effectivePathDirs,
        string command,
        IReadOnlyList<string> extensions)
    {
        var matches = new List<PathExecutableCandidate>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in effectivePathDirs)
        {
            if (!dir.Exists)
            {
                continue;
            }

            foreach (var ext in extensions)
            {
                var candidatePath = Path.Combine(dir.DirectoryPath, $"{command}{ext}");
                if (File.Exists(candidatePath) && seenFiles.Add(candidatePath))
                {
                    matches.Add(new PathExecutableCandidate(
                        command,
                        candidatePath,
                        dir.DirectoryPath,
                        dir.Origin,
                        dir.OrderIndex));
                }
            }
        }

        return matches;
    }

    private static bool IsCommandShadowIgnoredByVfox(
        string command,
        IReadOnlyList<VfoxDoctorIssue> vfoxIssues)
    {
        var mappedSdk = PackageDomainClassifier.TryResolveSuggestedVfoxSdk(command);
        foreach (var issue in vfoxIssues)
        {
            if (!issue.Ignored ||
                !issue.Code.StartsWith("path.shadowed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(issue.SdkName, command, StringComparison.OrdinalIgnoreCase) ||
                (mappedSdk is not null && string.Equals(issue.SdkName, mappedSdk, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> BuildSearchExtensions(string? rawPathExt)
    {
        var extensions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(rawPathExt))
        {
            extensions.AddRange(
                rawPathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(static token => token.StartsWith('.') ? token : $".{token}")
                    .Where(seen.Add));
        }

        extensions.AddRange(DefaultExecutableExtensions.Where(seen.Add));
        return extensions;
    }

    private static string ExpandKnownEnvironmentTokens(
        string rawSegment,
        IReadOnlyDictionary<string, string> env)
    {
        var current = rawSegment;
        foreach (var pair in env.Where(static pair => !string.IsNullOrEmpty(pair.Key)))
        {
            current = current.Replace($"%{pair.Key}%", pair.Value, StringComparison.OrdinalIgnoreCase);
        }

        return Environment.ExpandEnvironmentVariables(current);
    }

    private static bool TryGetEnvValue(
        IReadOnlyDictionary<string, string> env,
        string key,
        out string value)
    {
        if (env.TryGetValue(key, out var exact))
        {
            value = exact;
            return true;
        }

        var matched = env.FirstOrDefault(pair =>
            string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (matched.Key is not null)
        {
            value = matched.Value;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string? NormalizeDirOrNull(string? path)
        => LocalPathGuard.TryNormalizeLocalPath(path, out var safe)
            ? NormalizeDirForCompare(safe)
            : null;

    private static string NormalizeDirForCompare(string fullPath)
    {
        var trimmed = fullPath.Trim();
        return trimmed.Length > 3
            ? trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : trimmed;
    }
}
