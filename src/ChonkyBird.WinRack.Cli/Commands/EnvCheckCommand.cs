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
            var info = new FileInfo(settingsFilePath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return new SettingsProbeResult(WinRackSettings.CreateDefault(), "error");
            }

            bytes = AtomicFileWriter.ReadAllBytesShared(settingsFilePath);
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
    /// Checks cleanly whether <paramref name="locksDirectory"/> (or its nearest existing ancestor) allows file writes
    /// without creating persistent directories or leaving probe files behind.
    /// </summary>
    /// <param name="locksDirectory">Target lock directory path.</param>
    /// <returns><see langword="true"/> when writable; otherwise <see langword="false"/>.</returns>
    public static bool ProbeLocksDirectoryWritable(string locksDirectory)
    {
        if (string.IsNullOrWhiteSpace(locksDirectory))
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

        if (environment.TryGetValue("PATH", out var pathValue) && !string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var entry in EnumeratePathDirectories(pathValue))
            {
                var candidate = Path.Combine(entry, "vfox.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        foreach (var root in EnumerateScoopRootCandidates(environment, settings, userProfile))
        {
            var candidate = Path.Combine(root, "shims", "vfox.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var vfoxHome in EnumerateVfoxHomeCandidates(environment, settings))
        {
            var directCandidate = Path.Combine(vfoxHome, "vfox.exe");
            if (File.Exists(directCandidate))
            {
                return directCandidate;
            }

            var binCandidate = Path.Combine(vfoxHome, "bin", "vfox.exe");
            if (File.Exists(binCandidate))
            {
                return binCandidate;
            }
        }

        return null;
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
        if (!string.IsNullOrWhiteSpace(settings.CustomScoopRoot))
        {
            yield return settings.CustomScoopRoot.Trim();
        }

        if (environment.TryGetValue("SCOOP", out var envScoop) && !string.IsNullOrWhiteSpace(envScoop))
        {
            yield return envScoop.Trim();
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return Path.Combine(userProfile.Trim(), "scoop");
        }
    }

    private static IEnumerable<string> EnumerateVfoxHomeCandidates(
        IReadOnlyDictionary<string, string> environment,
        WinRackSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.CustomVfoxHome))
        {
            yield return settings.CustomVfoxHome.Trim();
        }

        if (environment.TryGetValue("VFOX_HOME", out var envVfox) && !string.IsNullOrWhiteSpace(envVfox))
        {
            yield return envVfox.Trim();
        }
    }

    private static IEnumerable<string> EnumeratePathDirectories(string pathValue)
    {
        var segments = pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var trimmed = segment.Trim('"');
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                yield return trimmed;
            }
        }
    }

    private static bool TryFindFileInDirectory(string directory, string[] fileNames, out string? foundPath)
    {
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            foreach (var fileName in fileNames)
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    foundPath = candidate;
                    return true;
                }
            }
        }

        foundPath = null;
        return false;
    }
}
