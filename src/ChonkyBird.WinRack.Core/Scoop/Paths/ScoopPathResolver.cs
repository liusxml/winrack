using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Paths;

/// <summary>
/// Implements WinRack's 5-tier Scoop <c>UserRoot</c> and <c>GlobalRoot</c> resolution without mutating upstream files.
/// </summary>
public sealed class ScoopPathResolver : IScoopPathResolver
{
    private const int MaxConfigBytes = 1024 * 1024;
    private static readonly string[] ShimFiles = ["scoop.ps1", "scoop.cmd"];

    private readonly Func<string, string?> _environmentVariableReader;
    private readonly string _userProfileDirectory;
    private readonly string _programDataDirectory;

    /// <summary>
    /// Initializes a new <see cref="ScoopPathResolver"/>.
    /// </summary>
    /// <param name="environmentVariableReader">Optional environment reader; defaults to <see cref="Environment.GetEnvironmentVariable(string)"/>.</param>
    /// <param name="userProfileDirectory">Optional user profile path override for testing.</param>
    /// <param name="programDataDirectory">Optional ProgramData path override for testing.</param>
    public ScoopPathResolver(
        Func<string, string?>? environmentVariableReader = null,
        string? userProfileDirectory = null,
        string? programDataDirectory = null)
    {
        _environmentVariableReader = environmentVariableReader ?? Environment.GetEnvironmentVariable;
        _userProfileDirectory = userProfileDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _programDataDirectory = programDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    }

    /// <inheritdoc />
    public string GetScoopConfigFilePath()
    {
        var xdgConfigHome = _environmentVariableReader("XDG_CONFIG_HOME");
        if (LocalPathGuard.TryNormalizeLocalPath(xdgConfigHome, out var safeXdg))
        {
            return Path.Combine(safeXdg, "scoop", "config.json");
        }

        return Path.Combine(_userProfileDirectory, ".config", "scoop", "config.json");
    }

    /// <inheritdoc />
    public WinRackResult<ScoopRootResolution> Resolve(WinRackSettings? settings = null)
    {
        var globalRoot = ResolveGlobalRoot();
        var globalExists = globalRoot is not null && Directory.Exists(Path.Combine(globalRoot, "apps"));

        if (!string.IsNullOrWhiteSpace(settings?.CustomScoopRoot))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(settings.CustomScoopRoot, out var customRoot) ||
                !ScoopCoreMarkerExists(customRoot))
            {
                return WinRackResult.Fail<ScoopRootResolution>(
                    WinRackErrorCode.ValidationFailed,
                    "Configured customScoopRoot is not a valid local directory containing apps\\scoop\\current.");
            }

            return WinRackResult.Ok(new ScoopRootResolution(
                customRoot,
                ScoopRootSource.CustomSetting,
                UserRootExists: true,
                globalRoot,
                globalExists));
        }

        var (userRoot, source) = ResolveAutomaticUserRoot();
        var userExists = userRoot is not null && ScoopCoreMarkerExists(userRoot);

        return WinRackResult.Ok(new ScoopRootResolution(
            userRoot,
            source,
            userExists,
            globalRoot,
            globalExists));
    }

    private (string? UserRoot, ScoopRootSource Source) ResolveAutomaticUserRoot()
    {
        var envScoop = _environmentVariableReader("SCOOP");
        if (LocalPathGuard.TryNormalizeLocalPath(envScoop, out var safeEnvScoop))
        {
            return (safeEnvScoop, ScoopRootSource.EnvironmentVariable);
        }

        var configuredRoot = TryReadConfiguredPaths().RootPath;
        if (configuredRoot is not null)
        {
            return (configuredRoot, ScoopRootSource.ScoopConfigFile);
        }

        var pathInferredRoot = TryInferRootFromPath();
        if (pathInferredRoot is not null)
        {
            return (pathInferredRoot, ScoopRootSource.PathInference);
        }

        if (!string.IsNullOrWhiteSpace(_userProfileDirectory))
        {
            var defaultCandidate = Path.Combine(_userProfileDirectory, "scoop");
            if (LocalPathGuard.TryNormalizeLocalPath(defaultCandidate, out var safeDefault))
            {
                return (safeDefault, ScoopRootSource.DefaultUserProfile);
            }
        }

        return (null, ScoopRootSource.None);
    }

    private (string? RootPath, string? GlobalPath) TryReadConfiguredPaths()
    {
        var configPath = GetScoopConfigFilePath();
        if (!LocalPathGuard.IsSafeLocalPath(configPath) || !File.Exists(configPath))
        {
            return (null, null);
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(configPath, MaxConfigBytes, out var bytes))
            {
                return (null, null);
            }

            var dto = JsonSerializer.Deserialize(
                AtomicFileWriter.StripUtf8Bom(bytes).Span,
                ScoopJsonContext.Default.ScoopUserConfigDto);
            if (dto is null)
            {
                return (null, null);
            }

            var normalizedRoot = LocalPathGuard.TryNormalizeLocalPath(dto.RootPath, out var safeRoot) ? safeRoot : null;
            var normalizedGlobal = LocalPathGuard.TryNormalizeLocalPath(dto.GlobalPath, out var safeGlobal) ? safeGlobal : null;
            return (normalizedRoot, normalizedGlobal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private string? TryInferRootFromPath()
    {
        var pathValue = _environmentVariableReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        var segments = pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir) || !Directory.Exists(safeDir))
            {
                continue;
            }

            foreach (var shim in ShimFiles)
            {
                if (!File.Exists(Path.Combine(safeDir, shim)))
                {
                    continue;
                }

                if (string.Equals(Path.GetFileName(safeDir.TrimEnd(Path.DirectorySeparatorChar)), "shims", StringComparison.OrdinalIgnoreCase))
                {
                    var parent = Path.GetDirectoryName(safeDir.TrimEnd(Path.DirectorySeparatorChar));
                    if (LocalPathGuard.TryNormalizeLocalPath(parent, out var safeRoot))
                    {
                        return safeRoot;
                    }
                }
            }
        }

        return null;
    }

    private string? ResolveGlobalRoot()
    {
        var envGlobal = _environmentVariableReader("SCOOP_GLOBAL");
        if (LocalPathGuard.TryNormalizeLocalPath(envGlobal, out var safeGlobal))
        {
            return safeGlobal;
        }

        var configuredGlobal = TryReadConfiguredPaths().GlobalPath;
        if (configuredGlobal is not null)
        {
            return configuredGlobal;
        }

        if (LocalPathGuard.TryNormalizeLocalPath(Path.Combine(_programDataDirectory, "scoop"), out var defaultGlobal))
        {
            return defaultGlobal;
        }

        return null;
    }

    private static bool ScoopCoreMarkerExists(string rootDirectory)
        => Directory.Exists(Path.Combine(rootDirectory, "apps", "scoop", "current"));
}
