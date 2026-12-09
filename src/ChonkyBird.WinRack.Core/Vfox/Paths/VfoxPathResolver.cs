using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.Paths;

/// <summary>
/// Implements multi-tier resolution for <c>vfox</c> home (<c>customVfoxHome</c>, <c>VFOX_HOME</c>,
/// <c>.vfox</c>, <c>.version-fox</c>) and <c>vfox.exe</c> discovery with <c>SemVer &gt;= 1.1.0</c> enforcement.
/// </summary>
public sealed class VfoxPathResolver : IVfoxPathResolver
{
    private const string DefaultExecutableFileName = "vfox.exe";
    private const string ConfigYamlFileName = "config.yaml";

    private readonly IProcessRunner _processRunner;
    private readonly IFreshEnvironmentProvider? _freshEnvironmentProvider;
    private readonly Func<string, string?> _environmentVariableReader;
    private readonly string _userProfileDirectory;
    private readonly string _programDataDirectory;
    private readonly string _executableFileName;
    private readonly bool _useFreshEnvironment;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxPathResolver"/>.
    /// </summary>
    /// <param name="processRunner">Child process runner used to probe <c>vfox --version</c>.</param>
    /// <param name="freshEnvironmentProvider">Optional fresh Registry environment reader for <c>PATH</c> scanning.</param>
    /// <param name="environmentVariableReader">Optional environment reader override for isolated testing.</param>
    /// <param name="userProfileDirectory">Optional user profile path override for isolated testing.</param>
    /// <param name="programDataDirectory">Optional ProgramData path override for isolated testing.</param>
    /// <param name="executableFileName">Target executable name (defaults to <c>vfox.exe</c>).</param>
    /// <param name="useFreshEnvironment">Whether probe subprocesses rebuild a fresh Windows environment block.</param>
    public VfoxPathResolver(
        IProcessRunner processRunner,
        IFreshEnvironmentProvider? freshEnvironmentProvider = null,
        Func<string, string?>? environmentVariableReader = null,
        string? userProfileDirectory = null,
        string? programDataDirectory = null,
        string executableFileName = DefaultExecutableFileName,
        bool useFreshEnvironment = true)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableFileName);

        var trimmedExeName = executableFileName.Trim();
        if (trimmedExeName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            throw new ArgumentException("Executable file name must not contain directory separators.", nameof(executableFileName));
        }

        _processRunner = processRunner;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _environmentVariableReader = environmentVariableReader ?? Environment.GetEnvironmentVariable;
        _userProfileDirectory = userProfileDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _programDataDirectory = programDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        _executableFileName = trimmedExeName;
        _useFreshEnvironment = useFreshEnvironment;
    }

    /// <inheritdoc />
    public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
    {
        var homeResult = ResolveHome(settings);
        if (!homeResult.TryGetSuccess(out var homeResolution))
        {
            homeResult.TryGetFailure(out var homeFailure);
            return WinRackResult.Fail<VfoxEnvironmentInfo>(
                homeFailure.Code,
                homeFailure.Detail,
                homeFailure.Parameters);
        }

        var scoopRoots = CollectCandidateScoopRoots(settings);
        var (executablePath, executableSource, isScoopManaged) = LocateExecutable(
            homeResolution.VfoxHome,
            homeResolution.HomeSource,
            scoopRoots);

        var configFilePath = homeResolution.VfoxHome is not null
            ? Path.Combine(homeResolution.VfoxHome, ConfigYamlFileName)
            : null;

        return WinRackResult.Ok(new VfoxEnvironmentInfo(
            VfoxHome: homeResolution.VfoxHome,
            HomeSource: homeResolution.HomeSource,
            HasBothDotVfoxAndLegacyHome: homeResolution.HasBothDotVfoxAndLegacyHome,
            ExecutablePath: executablePath,
            ExecutableSource: executableSource,
            Version: null,
            IsVersionSupported: false,
            IsScoopManaged: isScoopManaged,
            ConfigFilePath: configFilePath));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        var pathResult = ResolvePaths(settings);
        if (!pathResult.TryGetSuccess(out var env))
        {
            return pathResult;
        }

        if (string.IsNullOrWhiteSpace(env.ExecutablePath))
        {
            return WinRackResult.Ok(env);
        }

        var additionalEnv = !string.IsNullOrWhiteSpace(env.VfoxHome)
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["VFOX_HOME"] = env.VfoxHome,
            }
            : null;

        var request = new ProcessExecutionRequest
        {
            FilePath = env.ExecutablePath,
            Arguments = ["--version"],
            Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
            UseFreshEnvironment = _useFreshEnvironment,
            AdditionalEnvironmentVariables = additionalEnv,
            StandardInputText = null,
        };

        var execResult = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (!execResult.TryGetSuccess(out var processOutput))
        {
            execResult.TryGetFailure(out var execFailure);
            if (execFailure.Code == WinRackErrorCode.ProcessTimeout)
            {
                return WinRackResult.Fail<VfoxEnvironmentInfo>(
                    execFailure.Code,
                    execFailure.Detail,
                    execFailure.Parameters);
            }

            return WinRackResult.Ok(env);
        }

        var combinedOutput = $"{processOutput.StandardOutput}\n{processOutput.StandardError}";
        if (!VfoxSemVer.TryParse(combinedOutput, out var parsedVersion) || parsedVersion is null)
        {
            return WinRackResult.Ok(env);
        }

        return WinRackResult.Ok(env with
        {
            Version = parsedVersion,
            IsVersionSupported = parsedVersion.IsSupported,
        });
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        var probeResult = await ProbeAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!probeResult.TryGetSuccess(out var env))
        {
            return probeResult;
        }

        if (string.IsNullOrWhiteSpace(env.ExecutablePath))
        {
            return WinRackResult.Fail<VfoxEnvironmentInfo>(
                WinRackErrorCode.VfoxNotFound,
                "vfox executable was not found in customVfoxHome, Scoop, or PATH.");
        }

        if (env.Version is null)
        {
            return WinRackResult.Fail<VfoxEnvironmentInfo>(
                WinRackErrorCode.VfoxVersionTooOld,
                $"Could not parse vfox semantic version from '{env.ExecutablePath} --version'. WinRack requires vfox >= {VfoxSemVer.MinSupportedVersion}.");
        }

        if (!env.IsVersionSupported)
        {
            return WinRackResult.Fail<VfoxEnvironmentInfo>(
                WinRackErrorCode.VfoxVersionTooOld,
                $"Detected vfox version {env.Version}, but WinRack requires vfox >= {VfoxSemVer.MinSupportedVersion}.");
        }

        return WinRackResult.Ok(env);
    }

    private sealed record HomeResolution(
        string? VfoxHome,
        VfoxHomeSource HomeSource,
        bool HasBothDotVfoxAndLegacyHome);

    private WinRackResult<HomeResolution> ResolveHome(WinRackSettings? settings)
    {
        if (!string.IsNullOrWhiteSpace(settings?.CustomVfoxHome))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(settings.CustomVfoxHome, out var safeCustomHome))
            {
                return WinRackResult.Fail<HomeResolution>(
                    WinRackErrorCode.ValidationFailed,
                    "Configured customVfoxHome must be a valid local drive-rooted directory path.");
            }

            return WinRackResult.Ok(new HomeResolution(
                safeCustomHome,
                VfoxHomeSource.CustomSettings,
                HasBothDotVfoxAndLegacyHome: false));
        }

        var envVfoxHome = _environmentVariableReader("VFOX_HOME");
        if (LocalPathGuard.TryNormalizeLocalPath(envVfoxHome, out var safeEnvHome))
        {
            return WinRackResult.Ok(new HomeResolution(
                safeEnvHome,
                VfoxHomeSource.EnvironmentVariable,
                HasBothDotVfoxAndLegacyHome: false));
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(_userProfileDirectory, out var safeProfile))
        {
            return WinRackResult.Ok(new HomeResolution(null, VfoxHomeSource.None, false));
        }

        var dotVfox = Path.Combine(safeProfile, ".vfox");
        var legacyDotVersionFox = Path.Combine(safeProfile, ".version-fox");
        var dotVfoxExists = Directory.Exists(dotVfox);
        var legacyExists = Directory.Exists(legacyDotVersionFox);
        var hasBoth = dotVfoxExists && legacyExists;

        if (dotVfoxExists)
        {
            return WinRackResult.Ok(new HomeResolution(dotVfox, VfoxHomeSource.DefaultDotVfox, hasBoth));
        }

        if (legacyExists)
        {
            return WinRackResult.Ok(new HomeResolution(legacyDotVersionFox, VfoxHomeSource.LegacyDotVersionFox, hasBoth));
        }

        return WinRackResult.Ok(new HomeResolution(dotVfox, VfoxHomeSource.None, false));
    }

    private List<string> CollectCandidateScoopRoots(WinRackSettings? settings)
    {
        List<string> roots = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddIfValidLocal(string? candidate)
        {
            if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var safeRoot) && seen.Add(safeRoot))
            {
                roots.Add(safeRoot);
            }
        }

        AddIfValidLocal(settings?.CustomScoopRoot);
        AddIfValidLocal(_environmentVariableReader("SCOOP"));
        if (!string.IsNullOrWhiteSpace(_userProfileDirectory))
        {
            AddIfValidLocal(Path.Combine(_userProfileDirectory, "scoop"));
        }

        AddIfValidLocal(_environmentVariableReader("SCOOP_GLOBAL"));
        if (!string.IsNullOrWhiteSpace(_programDataDirectory))
        {
            AddIfValidLocal(Path.Combine(_programDataDirectory, "scoop"));
        }

        return roots;
    }

    private (string? Path, VfoxExecutableSource Source, bool IsScoopManaged) LocateExecutable(
        string? vfoxHome,
        VfoxHomeSource homeSource,
        IReadOnlyList<string> scoopRoots)
    {
        if (homeSource == VfoxHomeSource.CustomSettings && !string.IsNullOrWhiteSpace(vfoxHome))
        {
            string[] customCandidates =
            [
                Path.Combine(vfoxHome, _executableFileName),
                Path.Combine(vfoxHome, "bin", _executableFileName),
            ];

            var foundCustom = customCandidates.FirstOrDefault(File.Exists);
            if (foundCustom is not null)
            {
                return (foundCustom, VfoxExecutableSource.CustomVfoxHome, HasScoopVfoxAppPrefix(foundCustom, scoopRoots));
            }
        }

        foreach (var scoopRoot in scoopRoots)
        {
            var scoopCurrentExe = Path.Combine(scoopRoot, "apps", "vfox", "current", _executableFileName);
            if (File.Exists(scoopCurrentExe))
            {
                return (scoopCurrentExe, VfoxExecutableSource.ScoopCurrent, IsScoopManaged: true);
            }
        }

        foreach (var scoopRoot in scoopRoots)
        {
            var scoopShimExe = Path.Combine(scoopRoot, "shims", _executableFileName);
            if (File.Exists(scoopShimExe))
            {
                var managed = HasScoopVfoxAppPrefix(scoopShimExe, scoopRoots)
                    || Directory.Exists(Path.Combine(scoopRoot, "apps", "vfox"));
                return (scoopShimExe, VfoxExecutableSource.ScoopShims, managed);
            }
        }

        var pathValue = _environmentVariableReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue) && _freshEnvironmentProvider is not null)
        {
            var fresh = _freshEnvironmentProvider.GetFreshEnvironment();
            fresh.TryGetValue("PATH", out pathValue);
        }

        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var segment in pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
                {
                    continue;
                }

                var candidate = Path.Combine(safeDir, _executableFileName);
                if (File.Exists(candidate))
                {
                    return (candidate, VfoxExecutableSource.Path, HasScoopVfoxAppPrefix(candidate, scoopRoots));
                }
            }
        }

        return (null, VfoxExecutableSource.None, false);
    }

    private static bool HasScoopVfoxAppPrefix(string executablePath, IReadOnlyList<string> scoopRoots)
    {
        foreach (var root in scoopRoots)
        {
            var appPrefix = Path.Combine(root, "apps", "vfox") + Path.DirectorySeparatorChar;
            if (executablePath.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
