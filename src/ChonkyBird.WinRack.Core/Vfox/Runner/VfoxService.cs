using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Vfox.Runner;

/// <summary>
/// Default implementation of <see cref="IVfoxService"/> backed by <see cref="IVfoxPathResolver"/>
/// and <see cref="VfoxCommandRunner"/>.
/// </summary>
public sealed partial class VfoxService : IVfoxService
{
    private static readonly char[] LineSplitChars = ['\r', '\n'];
    private static readonly char[] BulletTrimChars = ['-', '*', '>', '•', '→', '|', ' '];
    private static readonly char[] ColumnSplitChars = ['\t', ' '];

    private static readonly FrozenSet<string> SkippedHeaderTokens =
        FrozenSet.ToFrozenSet(
            ["NAME", "SDK", "PLUGIN", "VERSION", "VERSIONS", "ALIAS", "PATH", "LOCATION", "AVAILABLE"],
            StringComparer.OrdinalIgnoreCase);

    private readonly IVfoxPathResolver _pathResolver;
    private readonly VfoxCommandRunner _commandRunner;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly Func<bool> _broadcastEnvironmentChange;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxService"/>.
    /// </summary>
    /// <param name="pathResolver">Resolved <c>vfox</c> paths and version probe service.</param>
    /// <param name="commandRunner">Guarded <c>vfox</c> process and domain lock runner.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customVfoxHome</c>.</param>
    /// <param name="broadcastEnvironmentChange">
    /// Optional post-lock <c>WM_SETTINGCHANGE</c> broadcaster override; defaults to
    /// <see cref="Win32EnvironmentInterop.BroadcastEnvironmentChange(uint)"/>.
    /// </param>
    public VfoxService(
        IVfoxPathResolver pathResolver,
        VfoxCommandRunner commandRunner,
        WinRackSettingsStore? settingsStore = null,
        Func<bool>? broadcastEnvironmentChange = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(commandRunner);

        _pathResolver = pathResolver;
        _commandRunner = commandRunner;
        _settingsStore = settingsStore;
        _broadcastEnvironmentChange = broadcastEnvironmentChange ?? (() => Win32EnvironmentInterop.BroadcastEnvironmentChange());
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        WinRackSettings? settings = null;
        if (_settingsStore is not null)
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (settingsResult.TryGetSuccess(out var loaded))
            {
                settings = loaded.Settings;
            }
        }

        return await _pathResolver.ProbeAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
    {
        var listResult = await _commandRunner.RunReadAsync(["list"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!listResult.TryGetSuccess(out var listCmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxInstalledSdk>>(listResult);
        }

        var currentMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentResult = await _commandRunner.RunReadAsync(["current"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (currentResult.TryGetSuccess(out var currentCmd))
        {
            ParseCurrentOutput(currentCmd.StandardOutput, currentMap);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(ParseInstalledSdks(listCmd.StandardOutput, currentMap));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunReadAsync(["available"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxPluginInfo>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>(ParseAvailablePlugins(cmd.StandardOutput));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<string>>> SearchVersionsAsync(
        string sdkName,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier for vfox search.");
        }

        var result = await _commandRunner.RunReadAsync(["search", normalizedSdk], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<string>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(ParseSearchVersions(cmd.StandardOutput));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(
        string pluginName,
        string? sourceUrl = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(pluginName, out var normalizedPlugin))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid vfox plugin identifier."));
        }

        List<string> args = ["add"];
        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            if (!TryValidatePluginSource(sourceUrl, out var normalizedUrl))
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                    WinRackErrorCode.ValidationFailed,
                    "Plugin source must be a valid http(s) URL or local path."));
            }

            args.Add("-s");
            args.Add(normalizedUrl);
        }

        args.Add(normalizedPlugin);
        return _commandRunner.RunWriteAsync(
            "vfox.plugin.add",
            args,
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => RunSingleIdentifierWriteAsync(
            "vfox.plugin.remove",
            "remove",
            pluginName,
            hasExplicitTimeout: false,
            postLockAction: null,
            onOutputLine,
            cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => RunSingleIdentifierWriteAsync(
            "vfox.plugin.update",
            "update",
            pluginName,
            hasExplicitTimeout: true,
            postLockAction: null,
            onOutputLine,
            cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => _commandRunner.RunWriteAsync(
            "vfox.plugin.updateAll",
            ["update", "--all"],
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
        string sdkName,
        string version,
        bool reinstall = false,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return ValueTask.FromResult(PropagateFailure<VfoxCommandResult>(targetResult));
        }

        IReadOnlyList<string> args = reinstall
            ? ["install", "--reinstall", specifier]
            : ["install", specifier];

        return _commandRunner.RunWriteAsync(
            reinstall ? "vfox.sdk.reinstall" : "vfox.sdk.install",
            args,
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return ValueTask.FromResult(PropagateFailure<VfoxCommandResult>(targetResult));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.sdk.uninstall",
            ["uninstall", specifier],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return ValueTask.FromResult(PropagateFailure<VfoxCommandResult>(targetResult));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.sdk.useGlobal",
            ["use", "-g", specifier],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            postLockAction: _broadcastEnvironmentChange,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(
        string sdkName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.sdk.unuseGlobal",
            ["unuse", "-g", normalizedSdk],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            postLockAction: _broadcastEnvironmentChange,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(
        string? sdkName = null,
        CancellationToken cancellationToken = default)
    {
        List<string> args = ["alias", "list"];
        string? scopedSdk = null;
        if (!string.IsNullOrWhiteSpace(sdkName))
        {
            if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
            {
                return WinRackResult.Fail<IReadOnlyList<VfoxAliasEntry>>(
                    WinRackErrorCode.ValidationFailed,
                    "Invalid SDK identifier for vfox alias list.");
            }

            scopedSdk = normalizedSdk;
            args.Add(normalizedSdk);
        }

        var result = await _commandRunner.RunReadAsync(args, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxAliasEntry>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(ParseAliases(cmd.StandardOutput, scopedSdk));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(
        string sdkName,
        string aliasName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk) ||
            !VfoxCommandRunner.TryValidateIdentifier(aliasName, out var normalizedAlias) ||
            !VfoxCommandRunner.TryValidateToken(version, out var normalizedVersion))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "SDK name, alias name, and version must be valid non-empty tokens."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.alias.set",
            ["alias", "set", normalizedSdk, normalizedAlias, normalizedVersion],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(
        string sdkName,
        string aliasName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk) ||
            !VfoxCommandRunner.TryValidateIdentifier(aliasName, out var normalizedAlias))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "SDK name and alias name must be valid identifiers."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.alias.unset",
            ["alias", "unset", normalizedSdk, normalizedAlias],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunReadAsync(["link", "--detect"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxLinkCandidate>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>(ParseLinkCandidates(cmd.StandardOutput));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(
        string sdkName,
        string directoryPath,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier for external link."));
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(directoryPath, out var normalizedDir) ||
            !LocalPathGuard.IsSafeLocalDirectoryTarget(normalizedDir))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "External SDK directory must be an existing safe local drive path."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.link.external",
            ["link", normalizedSdk, normalizedDir],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunReadAsync(["doctor", "--json"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<VfoxDoctorReport>(result);
        }

        return WinRackResult.Ok(ParseDoctorOutput(cmd.StandardOutput));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => _commandRunner.RunWriteAsync(
            "vfox.doctor.adopt",
            ["doctor", "--adopt"],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);

    private ValueTask<WinRackResult<VfoxCommandResult>> RunSingleIdentifierWriteAsync(
        string lockOperation,
        string subcommand,
        string identifier,
        bool hasExplicitTimeout,
        Func<bool>? postLockAction,
        Action<ProcessOutputLine>? onOutputLine,
        CancellationToken cancellationToken)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(identifier, out var normalized))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid vfox identifier."));
        }

        return _commandRunner.RunWriteAsync(
            lockOperation,
            [subcommand, normalized],
            timeout: null,
            hasExplicitTimeout: hasExplicitTimeout,
            onOutputLine: onOutputLine,
            postLockAction: postLockAction,
            cancellationToken: cancellationToken);
    }

    private static WinRackResult<string> BuildSdkVersionSpecifier(string sdkName, string version)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.ValidationFailed, "Invalid SDK identifier.");
        }

        if (!VfoxCommandRunner.TryValidateToken(version, out var normalizedVersion))
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.ValidationFailed, "Invalid SDK version token.");
        }

        return WinRackResult.Ok($"{normalizedSdk}@{normalizedVersion}");
    }

    private static bool TryValidatePluginSource(string rawSource, out string normalizedSource)
    {
        normalizedSource = string.Empty;
        if (!VfoxCommandRunner.TryValidateToken(rawSource, out var candidate))
        {
            return false;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            normalizedSource = candidate;
            return true;
        }

        if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var localPath))
        {
            normalizedSource = localPath;
            return true;
        }

        return false;
    }

    private static WinRackResult<T> PropagateFailure<T>(WinRackResult<VfoxCommandResult> failed)
    {
        failed.TryGetFailure(out var failure);
        return WinRackResult.Fail<T>(failure.Code, failure.Detail, failure.Parameters);
    }

    private static WinRackResult<T> PropagateFailure<T>(WinRackResult<string> failed)
    {
        failed.TryGetFailure(out var failure);
        return WinRackResult.Fail<T>(failure.Code, failure.Detail, failure.Parameters);
    }

    private static void ParseCurrentOutput(string output, Dictionary<string, string> activeBySdk)
    {
        foreach (var rawLine in SplitLines(output))
        {
            var cleaned = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(cleaned) || IsDividerOrHeader(cleaned))
            {
                continue;
            }

            if (TrySplitSdkAtVersion(cleaned, out var atSdk, out var atVersion))
            {
                activeBySdk[atSdk] = NormalizeVersionString(atVersion);
                continue;
            }

            var tokens = cleaned.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2 && IsSdkHeaderCandidate(tokens[0]))
            {
                var versionCandidate = StripMarkerWords(tokens[1]);
                if (!string.IsNullOrWhiteSpace(versionCandidate) && !SkippedHeaderTokens.Contains(versionCandidate))
                {
                    activeBySdk[tokens[0].TrimEnd(':')] = NormalizeVersionString(versionCandidate);
                }
            }
        }
    }

    private static List<VfoxInstalledSdk> ParseInstalledSdks(
        string output,
        Dictionary<string, string> currentBySdk)
    {
        var grouped = new Dictionary<string, List<VfoxSdkVersionInfo>>(StringComparer.OrdinalIgnoreCase);
        var orderedSdks = new List<string>();
        string? currentSectionSdk = null;

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || IsDividerOrHeader(trimmed))
            {
                continue;
            }

            if (TryParseTreeSectionHeader(rawLine, out var headerSdk))
            {
                currentSectionSdk = headerSdk;
                EnsureSdkGroup(headerSdk, grouped, orderedSdks);
                continue;
            }

            var line = CleanBulletLine(trimmed);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var isGlobal = ContainsGlobalMarker(rawLine);
            var isLinked = ContainsLinkedMarker(rawLine);

            if (TrySplitSdkAtVersion(line, out var inlineSdk, out var inlineVer))
            {
                currentSectionSdk = inlineSdk;
                AddInstalledEntry(inlineSdk, inlineVer, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                continue;
            }

            var tokens = line.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries);
            if (currentSectionSdk is not null && rawLine.Length > trimmed.Length && char.IsWhiteSpace(rawLine[0]))
            {
                var versionToken = ExtractFirstVersionToken(tokens);
                if (versionToken is not null)
                {
                    AddInstalledEntry(currentSectionSdk, versionToken, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }

                continue;
            }

            if (tokens.Length >= 2 && IsSdkHeaderCandidate(tokens[0]))
            {
                currentSectionSdk = tokens[0].TrimEnd(':');
                var versionToken = ExtractFirstVersionToken(tokens.Skip(1));
                if (versionToken is not null)
                {
                    AddInstalledEntry(currentSectionSdk, versionToken, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }
                else
                {
                    EnsureSdkGroup(currentSectionSdk, grouped, orderedSdks);
                }
            }
            else if (tokens.Length == 1 && currentSectionSdk is not null)
            {
                var versionToken = StripMarkerWords(tokens[0]);
                if (!string.IsNullOrWhiteSpace(versionToken))
                {
                    AddInstalledEntry(currentSectionSdk, versionToken, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }
            }
        }

        var results = new List<VfoxInstalledSdk>(orderedSdks.Count);
        foreach (var sdk in orderedSdks)
        {
            var entries = grouped[sdk];
            currentBySdk.TryGetValue(sdk, out var currentVer);

            var enriched = new List<VfoxSdkVersionInfo>(entries.Count);
            string? activeVersion = null;
            foreach (var entry in entries)
            {
                var matchesCurrent = currentVer is not null &&
                    string.Equals(NormalizeVersionString(entry.Version), currentVer, StringComparison.OrdinalIgnoreCase);
                var isGlobal = entry.IsCurrentGlobal || matchesCurrent;
                if (isGlobal && activeVersion is null)
                {
                    activeVersion = entry.Version;
                }

                enriched.Add(isGlobal == entry.IsCurrentGlobal
                    ? entry
                    : entry with { IsCurrentGlobal = true });
            }

            if (activeVersion is null && currentVer is not null)
            {
                activeVersion = currentVer;
            }

            results.Add(new VfoxInstalledSdk(sdk, activeVersion, enriched));
        }

        return results;
    }

    private static List<VfoxPluginInfo> ParseAvailablePlugins(string output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plugins = new List<VfoxPluginInfo>();

        foreach (var rawLine in SplitLines(output))
        {
            var cleaned = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(cleaned) || IsDividerOrHeader(cleaned))
            {
                continue;
            }

            var isInstalled = rawLine.Contains("(installed)", StringComparison.OrdinalIgnoreCase) ||
                rawLine.Contains("[installed]", StringComparison.OrdinalIgnoreCase) ||
                rawLine.TrimStart().StartsWith('*');

            var columns = SplitTableColumns(cleaned);
            if (columns.Count == 0)
            {
                continue;
            }

            var nameToken = StripMarkerWords(columns[0]);
            if (string.IsNullOrWhiteSpace(nameToken) ||
                SkippedHeaderTokens.Contains(nameToken) ||
                !VfoxCommandRunner.TryValidateIdentifier(nameToken, out var normalizedName) ||
                !seen.Add(normalizedName))
            {
                continue;
            }

            string? category = null;
            string? sourceUrl = null;
            for (var i = 1; i < columns.Count; i++)
            {
                var part = StripMarkerWords(columns[i]);
                if (string.IsNullOrWhiteSpace(part))
                {
                    continue;
                }

                if (part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    sourceUrl ??= part;
                }
                else
                {
                    category ??= part;
                }
            }

            plugins.Add(new VfoxPluginInfo(normalizedName, category, sourceUrl, isInstalled));
        }

        return plugins;
    }

    private static List<string> ParseSearchVersions(string output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var versions = new List<string>();

        foreach (var rawLine in SplitLines(output))
        {
            var cleaned = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(cleaned) ||
                IsDividerOrHeader(cleaned) ||
                cleaned.StartsWith("Please ", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("Select ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tokens = cleaned.Split([',', ' ', '\t', '|'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawToken in tokens)
            {
                var candidate = StripMarkerWords(rawToken);
                if (string.IsNullOrWhiteSpace(candidate) ||
                    SkippedHeaderTokens.Contains(candidate) ||
                    candidate.Equals("(latest)", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Equals("<-", StringComparison.Ordinal) ||
                    candidate.Equals("->", StringComparison.Ordinal))
                {
                    continue;
                }

                if (LooksLikeSearchVersionToken(candidate) && seen.Add(candidate))
                {
                    versions.Add(candidate);
                }
            }
        }

        return versions;
    }

    private static List<VfoxAliasEntry> ParseAliases(string output, string? scopedSdk)
    {
        var entries = new List<VfoxAliasEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentSdk = scopedSdk;

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || IsDividerOrHeader(trimmed))
            {
                continue;
            }

            if (TryParseTreeSectionHeader(rawLine, out var sectionSdk))
            {
                currentSdk = sectionSdk;
                continue;
            }

            var cleaned = CleanBulletLine(trimmed);
            var columns = SplitTableColumns(cleaned);
            if (columns.Count == 3 &&
                VfoxCommandRunner.TryValidateIdentifier(columns[0], out var colSdk) &&
                VfoxCommandRunner.TryValidateIdentifier(columns[1], out var colAlias) &&
                VfoxCommandRunner.TryValidateToken(columns[2], out var colVersion) &&
                !SkippedHeaderTokens.Contains(colSdk))
            {
                AddAliasEntry(colSdk, colAlias, NormalizeVersionString(colVersion), entries, seen);
                continue;
            }

            var eqParts = cleaned.Split(['=', ':'], 2, StringSplitOptions.TrimEntries);
            if (eqParts.Length == 2 && currentSdk is not null &&
                VfoxCommandRunner.TryValidateIdentifier(eqParts[0], out var kvAlias) &&
                VfoxCommandRunner.TryValidateToken(eqParts[1], out var kvVersion))
            {
                AddAliasEntry(currentSdk, kvAlias, NormalizeVersionString(kvVersion), entries, seen);
                continue;
            }

            if (columns.Count == 2 && currentSdk is not null &&
                VfoxCommandRunner.TryValidateIdentifier(columns[0], out var pairAlias) &&
                VfoxCommandRunner.TryValidateToken(columns[1], out var pairVersion) &&
                !SkippedHeaderTokens.Contains(pairAlias))
            {
                AddAliasEntry(currentSdk, pairAlias, NormalizeVersionString(pairVersion), entries, seen);
            }
        }

        return entries;
    }

    private static List<VfoxLinkCandidate> ParseLinkCandidates(string output)
    {
        var candidates = new List<VfoxLinkCandidate>();
        foreach (var rawLine in SplitLines(output))
        {
            var cleaned = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(cleaned) || IsDividerOrHeader(cleaned))
            {
                continue;
            }

            var pathMatch = WindowsPathRegex().Match(cleaned);
            if (!pathMatch.Success)
            {
                continue;
            }

            var path = pathMatch.Value.TrimEnd(')', ']', ',', ';');
            if (!LocalPathGuard.TryNormalizeLocalPath(path, out var normalizedPath))
            {
                continue;
            }

            var prefix = cleaned[..pathMatch.Index].Trim();
            var prefixTokens = prefix.Split([' ', '\t', '|', '@', ':'], StringSplitOptions.RemoveEmptyEntries);
            if (prefixTokens.Length == 0 || !VfoxCommandRunner.TryValidateIdentifier(prefixTokens[0], out var sdkName))
            {
                continue;
            }

            var detectedVersion = prefixTokens.Length >= 2 ? NormalizeVersionString(prefixTokens[1]) : null;
            candidates.Add(new VfoxLinkCandidate(sdkName, normalizedPath, detectedVersion));
        }

        return candidates;
    }

    private static VfoxDoctorReport ParseDoctorOutput(string rawOutput)
    {
        var trimmed = rawOutput.Trim();
        if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) &&
            TryParseDoctorJson(trimmed, rawOutput, out var jsonReport))
        {
            return jsonReport;
        }

        var issues = new List<VfoxDoctorIssue>();
        foreach (var rawLine in SplitLines(rawOutput))
        {
            var line = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(line) || IsDividerOrHeader(line))
            {
                continue;
            }

            var severity = ClassifyDoctorSeverity(line, explicitSeverity: null);
            var isDrift = line.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("drift", StringComparison.OrdinalIgnoreCase);
            var requiresAdopt = line.Contains("--adopt", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("adopt", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("receipt", StringComparison.OrdinalIgnoreCase);

            var code = isDrift ? "sdk.drift" : "doctor.message";
            issues.Add(new VfoxDoctorIssue(
                Code: code,
                Severity: severity,
                Message: line,
                IsSdkDrift: isDrift,
                RequiresAdopt: requiresAdopt));
        }

        var healthy = issues.All(static issue => issue.Severity is VfoxDoctorSeverity.Ok or VfoxDoctorSeverity.Info);
        return new VfoxDoctorReport(healthy, issues, rawOutput, ParsedFromJson: false);
    }

    private static bool TryParseDoctorJson(string trimmedJson, string rawOutput, out VfoxDoctorReport report)
    {
        report = default!;
        try
        {
            List<VfoxDoctorJsonItem>? items = null;
            bool? explicitHealthy = null;

            if (trimmedJson.StartsWith('['))
            {
                items = JsonSerializer.Deserialize(trimmedJson, VfoxJsonContext.Default.ListVfoxDoctorJsonItem);
            }
            else
            {
                var doc = JsonSerializer.Deserialize(trimmedJson, VfoxJsonContext.Default.VfoxDoctorJsonDocument);
                if (doc is not null)
                {
                    explicitHealthy = doc.Healthy;
                    items = doc.Issues ?? doc.Checks;
                }
            }

            if (items is null && explicitHealthy is null)
            {
                return false;
            }

            var issues = new List<VfoxDoctorIssue>(items?.Count ?? 0);
            if (items is not null)
            {
                foreach (var item in items)
                {
                    var code = FirstNonEmpty(item.Code, item.Id) ?? "doctor.check";
                    var message = FirstNonEmpty(item.Message, item.Summary, item.Detail) ?? code;
                    var severity = ClassifyDoctorSeverity(message, FirstNonEmpty(item.Severity, item.Status, item.Level));
                    var sdkName = FirstNonEmpty(item.SdkName, item.Sdk, item.Tool);
                    var suggestedAction = FirstNonEmpty(item.SuggestedAction, item.Suggestion);

                    var isDrift = code.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("drift", StringComparison.OrdinalIgnoreCase) ||
                        (suggestedAction?.Contains("--reinstall", StringComparison.OrdinalIgnoreCase) ?? false);
                    var requiresAdopt = code.Contains("adopt", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("receipt", StringComparison.OrdinalIgnoreCase) ||
                        (suggestedAction?.Contains("--adopt", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        message.Contains("adopt", StringComparison.OrdinalIgnoreCase);

                    issues.Add(new VfoxDoctorIssue(
                        Code: code,
                        Severity: severity,
                        Message: message,
                        SdkName: sdkName,
                        Version: item.Version,
                        SuggestedAction: suggestedAction,
                        IsSdkDrift: isDrift,
                        RequiresAdopt: requiresAdopt));
                }
            }

            var healthy = explicitHealthy ?? issues.All(static issue => issue.Severity is VfoxDoctorSeverity.Ok or VfoxDoctorSeverity.Info);
            report = new VfoxDoctorReport(healthy, issues, rawOutput, ParsedFromJson: true);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static VfoxDoctorSeverity ClassifyDoctorSeverity(string text, string? explicitSeverity)
    {
        if (!string.IsNullOrWhiteSpace(explicitSeverity))
        {
            var token = explicitSeverity.Trim();
            if (token.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("fail", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("failed", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Error;
            }

            if (token.Equals("warn", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("warning", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Warning;
            }

            if (token.Equals("ok", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("pass", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("passed", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Ok;
            }

            if (token.Equals("info", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Info;
            }
        }

        if (text.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("error", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Error;
        }

        if (text.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("warning", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("shadowed", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Warning;
        }

        if (text.Contains("[OK]", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Ok;
        }

        return VfoxDoctorSeverity.Info;
    }

    private static string[] SplitLines(string text)
        => text.Split(LineSplitChars, StringSplitOptions.RemoveEmptyEntries);

    private static string CleanBulletLine(string rawLine)
        => rawLine.Trim().TrimStart(BulletTrimChars).Trim();

    private static bool IsDividerOrHeader(string line)
    {
        if (line.All(static ch => ch is '-' or '=' or '+' or '|' or ' '))
        {
            return true;
        }

        return line.StartsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("SDK", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseTreeSectionHeader(string rawLine, out string sdkName)
    {
        sdkName = string.Empty;
        if (rawLine.Length == 0 || char.IsWhiteSpace(rawLine[0]))
        {
            return false;
        }

        var trimmed = rawLine.Trim();
        if (!trimmed.EndsWith(':'))
        {
            return false;
        }

        var candidate = trimmed[..^1].Trim();
        if (!VfoxCommandRunner.TryValidateIdentifier(candidate, out var normalized) ||
            SkippedHeaderTokens.Contains(normalized))
        {
            return false;
        }

        sdkName = normalized;
        return true;
    }

    private static bool TrySplitSdkAtVersion(string line, out string sdk, out string version)
    {
        sdk = string.Empty;
        version = string.Empty;

        var firstSpace = line.IndexOfAny(ColumnSplitChars);
        var head = firstSpace > 0 ? line[..firstSpace] : line;
        var atIdx = head.IndexOf('@');
        if (atIdx <= 0 || atIdx >= head.Length - 1)
        {
            return false;
        }

        var candidateSdk = head[..atIdx].Trim();
        var candidateVer = StripMarkerWords(head[(atIdx + 1)..]);
        if (!VfoxCommandRunner.TryValidateIdentifier(candidateSdk, out var normalizedSdk) ||
            string.IsNullOrWhiteSpace(candidateVer))
        {
            return false;
        }

        sdk = normalizedSdk;
        version = candidateVer;
        return true;
    }

    private static bool ContainsGlobalMarker(string line)
        => line.TrimStart().StartsWith('*') ||
           line.Contains("<-", StringComparison.Ordinal) ||
           line.Contains("(global)", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("[global]", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("(current)", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsLinkedMarker(string line)
        => line.Contains("(linked)", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("[linked]", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("(external)", StringComparison.OrdinalIgnoreCase);

    private static bool IsSdkHeaderCandidate(string token)
    {
        var candidate = token.TrimEnd(':');
        return VfoxCommandRunner.TryValidateIdentifier(candidate, out _) &&
               !SkippedHeaderTokens.Contains(candidate);
    }

    private static string? ExtractFirstVersionToken(IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
        {
            var cleaned = StripMarkerWords(token);
            if (!string.IsNullOrWhiteSpace(cleaned) &&
                !cleaned.Equals("<-", StringComparison.Ordinal) &&
                !cleaned.Equals("->", StringComparison.Ordinal))
            {
                return cleaned;
            }
        }

        return null;
    }

    private static readonly string[] InlineMarkerTags =
    [
        "(installed)",
        "[installed]",
        "(global)",
        "[global]",
        "(current)",
        "(linked)",
        "[linked]",
        "(external)",
    ];

    private static string StripMarkerWords(string token)
    {
        var current = token.Trim().Trim('*', ',', ';');
        foreach (var marker in InlineMarkerTags)
        {
            current = current.Replace(marker, string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        return current.Trim().Trim('*', ',', ';');
    }

    private static string NormalizeVersionString(string version)
    {
        var trimmed = version.Trim();
        if ((trimmed.StartsWith('v') || trimmed.StartsWith('V')) &&
            trimmed.Length > 1 &&
            char.IsAsciiDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    private static bool LooksLikeSearchVersionToken(string token)
    {
        var normalized = NormalizeVersionString(token);
        return normalized.Length > 0 &&
               normalized.Any(static ch => char.IsAsciiDigit(ch)) &&
               !normalized.Contains(":\\", StringComparison.Ordinal);
    }

    private static List<string> SplitTableColumns(string line)
    {
        var pipeParts = line.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pipeParts.Length > 1)
        {
            return [.. pipeParts];
        }

        var wideParts = WideWhitespaceRegex().Split(line)
            .Select(static s => s.Trim())
            .Where(static s => s.Length > 0)
            .ToList();
        if (wideParts.Count > 1)
        {
            return wideParts;
        }

        return [.. line.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries)];
    }

    private static void EnsureSdkGroup(
        string sdk,
        Dictionary<string, List<VfoxSdkVersionInfo>> grouped,
        List<string> orderedSdks)
    {
        if (!grouped.ContainsKey(sdk))
        {
            grouped[sdk] = [];
            orderedSdks.Add(sdk);
        }
    }

    private static void AddInstalledEntry(
        string sdk,
        string version,
        bool isGlobal,
        bool isLinked,
        string rawLabel,
        Dictionary<string, List<VfoxSdkVersionInfo>> grouped,
        List<string> orderedSdks)
    {
        EnsureSdkGroup(sdk, grouped, orderedSdks);
        var normalizedVer = NormalizeVersionString(version);
        var list = grouped[sdk];

        var existingIdx = list.FindIndex(item => string.Equals(item.Version, normalizedVer, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            var existing = list[existingIdx];
            list[existingIdx] = existing with
            {
                IsCurrentGlobal = existing.IsCurrentGlobal || isGlobal,
                IsLinkedExternal = existing.IsLinkedExternal || isLinked,
            };
            return;
        }

        list.Add(new VfoxSdkVersionInfo(sdk, normalizedVer, isGlobal, isLinked, rawLabel));
    }

    private static void AddAliasEntry(
        string sdk,
        string alias,
        string version,
        List<VfoxAliasEntry> entries,
        HashSet<string> seen)
    {
        if (seen.Add($"{sdk}\0{alias}"))
        {
            entries.Add(new VfoxAliasEntry(sdk, alias, version));
        }
    }

    private static string? FirstNonEmpty(params string?[] candidates)
        => candidates.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex WideWhitespaceRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex WindowsPathRegex();
}
