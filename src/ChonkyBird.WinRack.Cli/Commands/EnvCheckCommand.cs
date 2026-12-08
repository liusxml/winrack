using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Execution context passed to an <see cref="ICliCommand"/>.
/// </summary>
/// <param name="CommandName">Normalized invoked command token.</param>
/// <param name="Arguments">Remaining positional/flag arguments after extracting <c>--json</c>.</param>
/// <param name="JsonOutput">Whether the caller requested machine-readable <c>--json</c> output.</param>
/// <param name="Culture">Resolved effective UI culture for localized output.</param>
/// <param name="StandardOutput">Destination writer for standard output.</param>
/// <param name="StandardError">Destination writer for human-readable error output.</param>
public sealed record CliCommandContext(
    string CommandName,
    IReadOnlyList<string> Arguments,
    bool JsonOutput,
    CultureInfo Culture,
    TextWriter StandardOutput,
    TextWriter StandardError);

/// <summary>
/// Represents a dispatchable synchronous WinRack CLI command.
/// </summary>
public interface ICliCommand
{
    /// <summary>
    /// Gets the primary command verb used for routing (for example, <c>env-check</c>).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Executes the command and returns a canonical exit code.
    /// </summary>
    /// <param name="context">Parsed execution context and output streams.</param>
    /// <param name="cancellationToken">Cancellation token linked to Ctrl+C / caller shutdown.</param>
    /// <returns>Process exit code.</returns>
    Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Outcome of a strictly read-only <c>settings.json</c> inspection.
/// </summary>
/// <param name="Settings">Parsed or fallback default settings.</param>
/// <param name="Status">Status token (<c>loaded</c>, <c>default</c>, <c>corrupted</c>, <c>unsupported_schema</c>, or <c>error</c>).</param>
public sealed record SettingsProbeResult(
    WinRackSettings Settings,
    string Status);

/// <summary>
/// Implements the read-only <c>winrack env-check [--json]</c> (<c>L0</c>) command.
/// </summary>
public sealed class EnvCheckCommand : ICliCommand
{
    private const int MaxSettingsFileBytes = 2 * 1024 * 1024;

    private static readonly string[] ScoopShimCandidates = ["scoop.cmd", "scoop.ps1"];

    private readonly IWinRackPathProvider _pathProvider;
    private readonly Func<IReadOnlyDictionary<string, string>> _environmentProvider;
    private readonly string? _userProfileOverride;

    /// <summary>
    /// Initializes a new <see cref="EnvCheckCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="environmentProvider">Optional fresh/process environment reader; defaults to <see cref="Win32FreshEnvironmentProvider"/>.</param>
    /// <param name="userProfileOverride">Optional user profile path override for testing.</param>
    public EnvCheckCommand(
        IWinRackPathProvider pathProvider,
        Func<IReadOnlyDictionary<string, string>>? environmentProvider = null,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        _pathProvider = pathProvider;
        _environmentProvider = environmentProvider ?? ReadEnvironmentSafe;
        _userProfileOverride = userProfileOverride;
    }

    /// <inheritdoc />
    public string Name => "env-check";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            var invalidMessage = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.InvalidArguments, context.Culture);
            await CliCommandRouter.WriteErrorAsync(
                context.StandardOutput,
                context.StandardError,
                context.JsonOutput,
                Name,
                WinRackErrorCode.InvalidArguments,
                invalidMessage,
                context.Culture).ConfigureAwait(false);
            return CliExitCodes.InvalidArguments;
        }

        var settingsProbe = InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        var locksWritable = ProbeLocksDirectoryWritable(_pathProvider.LocksDirectory);
        var env = _environmentProvider();
        var userProfile = _userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var scoopExe = DetectScoopExecutable(env, settingsProbe.Settings, userProfile);
        var vfoxExe = DetectVfoxExecutable(env, settingsProbe.Settings, userProfile);

        var homeMode = "default";
        if (_pathProvider.IsCustomHomeActive)
        {
            homeMode = "custom";
        }
        else if (_pathProvider.IsPortableMode)
        {
            homeMode = "portable";
        }

        var data = new EnvCheckData(
            DataRoot: _pathProvider.DataRoot,
            HomeMode: homeMode,
            IsPortableMode: _pathProvider.IsPortableMode,
            IsCustomHomeActive: _pathProvider.IsCustomHomeActive,
            EffectiveLanguage: context.Culture.Name,
            SettingsStatus: settingsProbe.Status,
            LocksDirectory: _pathProvider.LocksDirectory,
            LocksDirectoryWritable: locksWritable,
            ScoopDetected: scoopExe is not null,
            ScoopExecutablePath: scoopExe,
            VfoxDetected: vfoxExe is not null,
            VfoxExecutablePath: vfoxExe);

        if (context.JsonOutput)
        {
            var envelope = CliEnvelopes.Success(Name, data);
            var json = JsonSerializer.Serialize(envelope, CliJsonContext.Default.CliJsonEnvelopeEnvCheckData);
            await context.StandardOutput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var text = HumanOutputFormatter.FormatEnvCheck(data, context.Culture);
            await context.StandardOutput.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    /// <summary>
    /// Reads and inspects <c>settings.json</c> strictly read-only without acquiring locks or mutating corrupt files.
    /// </summary>
    /// <param name="settingsFilePath">Full path to <c>settings.json</c>.</param>
    /// <returns>The parsed or fallback <see cref="SettingsProbeResult"/>.</returns>
    public static SettingsProbeResult InspectSettingsReadOnly(string settingsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);

        if (!File.Exists(settingsFilePath))
        {
            return new SettingsProbeResult(WinRackSettings.CreateDefault(), "default");
        }

        byte[] bytes;
        try
        {
            if (!TryReadBoundedBytesShared(settingsFilePath, MaxSettingsFileBytes, out bytes))
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "error");
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SettingsProbeResult(WinRackSettings.CreateDefault(), "default");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new SettingsProbeResult(WinRackSettings.CreateDefault(), "error");
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
            }

            if (doc.RootElement.TryGetProperty("schemaVersion", out var versionProp))
            {
                if (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt32(out var docSchemaVersion))
                {
                    return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
                }

                if (docSchemaVersion > WinRackSettings.CurrentSchemaVersion)
                {
                    return new SettingsProbeResult(WinRackSettings.CreateDefault(), "unsupported_schema");
                }

                if (docSchemaVersion < 1)
                {
                    return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
                }
            }

            var parsed = JsonSerializer.Deserialize(bytes, FoundationJsonContext.Default.WinRackSettings);
            if (parsed is null)
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
            }

            if (parsed.SchemaVersion > WinRackSettings.CurrentSchemaVersion)
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "unsupported_schema");
            }

            if (parsed.SchemaVersion < 1)
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
            }

            var safeLanguage = Enum.IsDefined(parsed.Language) ? parsed.Language : WinRackLanguage.System;
            var normalized = parsed.Language == safeLanguage
                ? parsed
                : parsed with { Language = safeLanguage };

            return new SettingsProbeResult(normalized, "loaded");
        }
        catch (JsonException)
        {
            return new SettingsProbeResult(WinRackSettings.CreateDefault(), "corrupted");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> resolves to a rooted local drive path
    /// rather than a UNC share, network drive, device namespace, or relative path.
    /// </summary>
    /// <param name="path">Candidate directory or file path.</param>
    /// <returns><see langword="true"/> if safe to probe on the local host; otherwise <see langword="false"/>.</returns>
    public static bool IsSafeLocalProbePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim().Trim('"').Trim();
        if (trimmed.Length < 3 ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (!char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (fullPath.Length < 3 ||
            fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            !char.IsAsciiLetter(fullPath[0]) ||
            fullPath[1] != ':' ||
            fullPath[2] != '\\')
        {
            return false;
        }

        try
        {
            var drive = new DriveInfo(fullPath[..1]);
            return drive.DriveType != DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks cleanly whether <paramref name="locksDirectory"/> (or its nearest existing ancestor) allows file writes
    /// without creating persistent directories or leaving probe files behind.
    /// </summary>
    /// <param name="locksDirectory">Target lock directory path.</param>
    /// <returns><see langword="true"/> when writable; otherwise <see langword="false"/>.</returns>
    public static bool ProbeLocksDirectoryWritable(string locksDirectory)
    {
        if (!IsSafeLocalProbePath(locksDirectory))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(locksDirectory);
            if (File.Exists(fullPath))
            {
                return false;
            }

            var candidate = fullPath;
            while (!Directory.Exists(candidate))
            {
                if (File.Exists(candidate))
                {
                    return false;
                }

                var parent = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                candidate = parent;
            }

            var probePath = Path.Combine(candidate, $".winrack-probe-{Guid.NewGuid():N}.tmp");
            using var probeStream = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Performs a lightweight read-only probe for a Scoop installation without modifying external files or spawning processes.
    /// </summary>
    /// <param name="environment">Environment variables dictionary.</param>
    /// <param name="settings">Effective WinRack settings (checked for custom Scoop root).</param>
    /// <param name="userProfile">Resolved user profile directory.</param>
    /// <returns>Detected Scoop shim path, or <see langword="null"/>.</returns>
    public static string? DetectScoopExecutable(
        IReadOnlyDictionary<string, string> environment,
        WinRackSettings settings,
        string? userProfile)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(settings);

        foreach (var root in EnumerateScoopRootCandidates(environment, settings, userProfile))
        {
            var shimsDir = Path.Combine(root, "shims");
            if (TryFindFileInDirectory(shimsDir, ScoopShimCandidates, out var found))
            {
                return found;
            }
        }

        if (environment.TryGetValue("PATH", out var pathValue) && !string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var entry in EnumeratePathDirectories(pathValue))
            {
                if (TryFindFileInDirectory(entry, ScoopShimCandidates, out var found))
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Performs a lightweight read-only probe for a <c>vfox.exe</c> binary without spawning processes.
    /// </summary>
    /// <param name="environment">Environment variables dictionary.</param>
    /// <param name="settings">Effective WinRack settings (checked for custom <c>vfox</c> home).</param>
    /// <param name="userProfile">Resolved user profile directory.</param>
    /// <returns>Detected <c>vfox.exe</c> path, or <see langword="null"/>.</returns>
    public static string? DetectVfoxExecutable(
        IReadOnlyDictionary<string, string> environment,
        WinRackSettings settings,
        string? userProfile)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(settings);

        foreach (var vfoxHome in EnumerateVfoxHomeCandidates(environment, settings))
        {
            if (TryFindLocalFile(Path.Combine(vfoxHome, "vfox.exe"), out var directCandidate))
            {
                return directCandidate;
            }

            if (TryFindLocalFile(Path.Combine(vfoxHome, "bin", "vfox.exe"), out var binCandidate))
            {
                return binCandidate;
            }
        }

        foreach (var root in EnumerateScoopRootCandidates(environment, settings, userProfile))
        {
            if (TryFindLocalFile(Path.Combine(root, "apps", "vfox", "current", "vfox.exe"), out var appCandidate))
            {
                return appCandidate;
            }

            if (TryFindLocalFile(Path.Combine(root, "shims", "vfox.exe"), out var shimCandidate))
            {
                return shimCandidate;
            }
        }

        if (environment.TryGetValue("PATH", out var pathValue) && !string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var entry in EnumeratePathDirectories(pathValue))
            {
                if (TryFindLocalFile(Path.Combine(entry, "vfox.exe"), out var pathCandidate))
                {
                    return pathCandidate;
                }
            }
        }

        return null;
    }

    private static bool TryReadBoundedBytesShared(string path, int maxBytes, out byte[] bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.SequentialScan);

        if (stream.CanSeek && stream.Length > maxBytes)
        {
            bytes = [];
            return false;
        }

        var initialCapacity = stream.CanSeek ? (int)Math.Min(stream.Length, maxBytes) : 4096;
        using var buffer = new MemoryStream(initialCapacity);
        var chunk = new byte[8192];
        var totalRead = 0;

        while (true)
        {
            var maxRemaining = (maxBytes + 1) - totalRead;
            if (maxRemaining <= 0)
            {
                bytes = [];
                return false;
            }

            var toRead = Math.Min(chunk.Length, maxRemaining);
            var read = stream.Read(chunk.AsSpan(0, toRead));
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                bytes = [];
                return false;
            }

            buffer.Write(chunk.AsSpan(0, read));
        }

        bytes = buffer.ToArray();
        return true;
    }

    private static IReadOnlyDictionary<string, string> ReadEnvironmentSafe()
    {
        try
        {
            return new Win32FreshEnvironmentProvider().GetFreshEnvironment();
        }
        catch (Win32Exception)
        {
            var fallback = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    fallback[key] = value;
                }
            }

            return fallback;
        }
    }

    private static IEnumerable<string> EnumerateScoopRootCandidates(
        IReadOnlyDictionary<string, string> environment,
        WinRackSettings settings,
        string? userProfile)
    {
        if (TryNormalizeSafeLocalPath(settings.CustomScoopRoot, out var customScoop))
        {
            yield return customScoop;
        }

        if (environment.TryGetValue("SCOOP", out var envScoop) &&
            TryNormalizeSafeLocalPath(envScoop, out var safeEnvScoop))
        {
            yield return safeEnvScoop;
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var profileScoop = Path.Combine(userProfile.Trim(), "scoop");
            if (TryNormalizeSafeLocalPath(profileScoop, out var safeProfileScoop))
            {
                yield return safeProfileScoop;
            }
        }
    }

    private static IEnumerable<string> EnumerateVfoxHomeCandidates(
        IReadOnlyDictionary<string, string> environment,
        WinRackSettings settings)
    {
        if (TryNormalizeSafeLocalPath(settings.CustomVfoxHome, out var customVfox))
        {
            yield return customVfox;
        }

        if (environment.TryGetValue("VFOX_HOME", out var envVfox) &&
            TryNormalizeSafeLocalPath(envVfox, out var safeEnvVfox))
        {
            yield return safeEnvVfox;
        }
    }

    private static IEnumerable<string> EnumeratePathDirectories(string pathValue)
    {
        var segments = pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            if (TryNormalizeSafeLocalPath(segment, out var safeSegment))
            {
                yield return safeSegment;
            }
        }
    }

    private static bool TryNormalizeSafeLocalPath(string? candidate, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var trimmed = candidate.Trim().Trim('"').Trim();
            if (IsSafeLocalProbePath(trimmed))
            {
                normalized = trimmed;
                return true;
            }
        }

        normalized = string.Empty;
        return false;
    }

    private static bool TryFindFileInDirectory(string directory, string[] fileNames, out string? foundPath)
    {
        if (IsSafeLocalProbePath(directory) && Directory.Exists(directory))
        {
            foreach (var fileName in fileNames)
            {
                if (TryFindLocalFile(Path.Combine(directory, fileName), out foundPath))
                {
                    return true;
                }
            }
        }

        foundPath = null;
        return false;
    }

    private static bool TryFindLocalFile(string candidatePath, out string? foundPath)
    {
        if (IsSafeLocalProbePath(candidatePath) && File.Exists(candidatePath))
        {
            foundPath = candidatePath;
            return true;
        }

        foundPath = null;
        return false;
    }
}
