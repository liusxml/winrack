using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using VYaml;
using VYaml.Parser;
using VYaml.Serialization;

namespace ChonkyBird.WinRack.Core.Vfox.Config;

/// <summary>
/// Manages reflection-free reads and safe updates of <c>vfox</c>'s <c>config.yaml</c>.
/// Non-sensitive configuration updates invoke <c>vfox config</c> natively to preserve user comments,
/// while credential-bearing proxy writes bypass CLI arguments and perform comment-preserving atomic writes
/// under <see cref="LockDomain.Vfox"/>.
/// </summary>
public sealed partial class VfoxConfigStore
{
    private const int MaxConfigBytes = 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly FrozenDictionary<string, string> CanonicalKeys =
        FrozenDictionary.ToFrozenDictionary(
            [
                new KeyValuePair<string, string>("storage.sdkPath", "storage.sdkPath"),
                new KeyValuePair<string, string>("proxy.enable", "proxy.enable"),
                new KeyValuePair<string, string>("proxy.url", "proxy.url"),
                new KeyValuePair<string, string>("path.mode", "path.mode"),
                new KeyValuePair<string, string>("path.preserve", "path.preserve"),
                new KeyValuePair<string, string>("legacyVersionFile.enable", "legacyVersionFile.enable"),
                new KeyValuePair<string, string>("legacyVersionFile.strategy", "legacyVersionFile.strategy"),
                new KeyValuePair<string, string>("registry.address", "registry.address"),
                new KeyValuePair<string, string>("diagnostics.ignore", "diagnostics.ignore"),
            ],
            StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ScoopProxySentinels =
        FrozenSet.ToFrozenSet(["default", "currentuser"], StringComparer.OrdinalIgnoreCase);

    private readonly IVfoxPathResolver _pathResolver;
    private readonly VfoxCommandRunner _commandRunner;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxConfigStore"/>.
    /// </summary>
    /// <param name="pathResolver">Resolved <c>vfox</c> path provider.</param>
    /// <param name="commandRunner">Guarded <c>vfox</c> CLI runner.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Vfox"/>.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customVfoxHome</c>.</param>
    /// <param name="changeJournal">Optional rollback snapshot journal recording <see cref="ChangeTrigger.VfoxConfig"/>.</param>
    /// <param name="auditLogWriter">Optional operational audit writer.</param>
    /// <param name="timeProvider">Optional injectable time provider.</param>
    public VfoxConfigStore(
        IVfoxPathResolver pathResolver,
        VfoxCommandRunner commandRunner,
        ICrossProcessLockManager lockManager,
        AtomicFileWriter? atomicFileWriter = null,
        WinRackSettingsStore? settingsStore = null,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathResolver = pathResolver;
        _commandRunner = commandRunner;
        _lockManager = lockManager;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _settingsStore = settingsStore;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Loads and deserializes <c>config.yaml</c> via source-generated <c>VYaml</c>, returning defaults if absent.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Typed <see cref="VfoxConfigDocument"/> snapshot or structured validation/corruption failure.</returns>
    public async ValueTask<WinRackResult<VfoxConfigDocument>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var envResult = await ResolveEnvironmentPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(envFailure.Code, envFailure.Detail, envFailure.Parameters);
        }

        if (string.IsNullOrWhiteSpace(env.ConfigFilePath) || !File.Exists(env.ConfigFilePath))
        {
            return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: false));
        }

        try
        {
            var (readOk, rawBytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                env.ConfigFilePath,
                MaxConfigBytes,
                cancellationToken).ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<VfoxConfigDocument>(
                    WinRackErrorCode.ValidationFailed,
                    $"vfox config.yaml exceeds the {MaxConfigBytes} byte safety limit.");
            }

            var stripped = AtomicFileWriter.StripUtf8Bom(rawBytes);
            if (stripped.Length == 0)
            {
                return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: true));
            }

            var text = Utf8NoBom.GetString(stripped.Span);
            if (IsWhitespaceOrCommentsOnly(text))
            {
                return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: true));
            }

            var root = VfoxYamlContext.Deserialize(stripped);
            if (root is null)
            {
                return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: true));
            }

            return WinRackResult.Ok(MapToDocument(env.ConfigFilePath, root));
        }
        catch (Exception ex) when (
            ex is YamlException or YamlSerializerException or YamlParserException or YamlTokenizerException or DecoderFallbackException)
        {
            return WinRackResult.Fail<VfoxConfigDocument>(
                WinRackErrorCode.ConfigCorrupted,
                $"Malformed vfox config.yaml: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<VfoxConfigDocument>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    /// <summary>
    /// Updates an allowlisted <c>vfox</c> configuration key via <c>vfox config</c>, or delegates credential-bearing
    /// <c>proxy.url</c> updates directly to <see cref="SyncProxyAsync"/> so secrets never appear in CLI arguments.
    /// </summary>
    /// <param name="key">Dotted key name (for example <c>path.mode</c> or <c>storage.sdkPath</c>).</param>
    /// <param name="value">Desired scalar or comma-delimited value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="VfoxConfigDocument"/> or validation/execution error.</returns>
    public async ValueTask<WinRackResult<VfoxConfigDocument>> SetValueAsync(
        string key,
        string? value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key) || !CanonicalKeys.TryGetValue(key.Trim(), out var canonicalKey))
        {
            return WinRackResult.Fail<VfoxConfigDocument>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported vfox configuration key.");
        }

        if (canonicalKey.Equals("proxy.url", StringComparison.Ordinal))
        {
            if (IsScoopProxySentinel(value))
            {
                return WinRackResult.Fail<VfoxConfigDocument>(
                    WinRackErrorCode.ValidationFailed,
                    "Scoop proxy keywords ('default'/'currentuser') cannot be used in vfox config.yaml.");
            }

            if (ContainsProxyCredentials(value))
            {
                var currentLoad = await LoadAsync(cancellationToken).ConfigureAwait(false);
                var currentEnable = !currentLoad.TryGetSuccess(out var currentDoc) || currentDoc.ProxyEnable;
                return await SyncProxyAsync(currentEnable, value, cancellationToken).ConfigureAwait(false);
            }
        }

        var valueValidation = ValidateAndNormalizeConfigValue(canonicalKey, value);
        if (!valueValidation.TryGetSuccess(out var normalizedValue))
        {
            valueValidation.TryGetFailure(out var valFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(valFailure.Code, valFailure.Detail, valFailure.Parameters);
        }

        var envResult = await ResolveEnvironmentPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(envFailure.Code, envFailure.Detail, envFailure.Parameters);
        }

        var snapshotId = await TryRecordPreChangeSnapshotAsync(
            env.ConfigFilePath,
            SensitiveDataRedactor.Redact($"Update vfox {canonicalKey} = {normalizedValue}"),
            cancellationToken).ConfigureAwait(false);

        var runResult = await _commandRunner.RunWriteAsync(
            "vfox.config.set",
            ["config", canonicalKey, normalizedValue],
            timeout: null,
            hasExplicitTimeout: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!runResult.TryGetSuccess(out _))
        {
            runResult.TryGetFailure(out var runFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(runFailure.Code, runFailure.Detail, runFailure.Parameters);
        }

        if (snapshotId is not null && _changeJournal is not null)
        {
            await _changeJournal.FinalizePostChangeStateAsync(snapshotId, cancellationToken).ConfigureAwait(false);
        }

        return await LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates <c>proxy.enable</c> and <c>proxy.url</c> in <c>config.yaml</c> via comment-preserving atomic YAML replacement
    /// under <see cref="LockDomain.Vfox"/> so embedded proxy credentials never traverse process command lines.
    /// </summary>
    /// <param name="enable">Whether the HTTP/HTTPS proxy should be enabled.</param>
    /// <param name="proxyUrl">Optional proxy endpoint URL (supports <c>user:pass@host:port</c>; rejects Scoop sentinels).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="VfoxConfigDocument"/> or validation failure.</returns>
    public async ValueTask<WinRackResult<VfoxConfigDocument>> SyncProxyAsync(
        bool enable,
        string? proxyUrl,
        CancellationToken cancellationToken = default)
    {
        if (IsScoopProxySentinel(proxyUrl))
        {
            return WinRackResult.Fail<VfoxConfigDocument>(
                WinRackErrorCode.ValidationFailed,
                "Scoop proxy keywords ('default'/'currentuser') cannot be written to vfox config.yaml.");
        }

        string? normalizedProxyUrl = null;
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var trimmedUrl = proxyUrl.Trim();
            if (!TryValidateProxyUrl(trimmedUrl))
            {
                return WinRackResult.Fail<VfoxConfigDocument>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox proxy URL must be a valid HTTP, HTTPS, or SOCKS URI without control characters.");
            }

            normalizedProxyUrl = trimmedUrl;
        }

        var envResult = await ResolveEnvironmentPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(envFailure.Code, envFailure.Detail, envFailure.Parameters);
        }

        if (string.IsNullOrWhiteSpace(env.ConfigFilePath))
        {
            return WinRackResult.Fail<VfoxConfigDocument>(
                WinRackErrorCode.ValidationFailed,
                "Unable to resolve vfox config.yaml target path.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Vfox,
            "vfox.config.syncProxy",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(lockFailure.Code, lockFailure.Detail, lockFailure.Parameters);
        }

        var redactedSummary = SensitiveDataRedactor.Redact(
            $"Sync vfox proxy (enable={enable}, url={normalizedProxyUrl ?? "<empty>"})");

        await using (lease.ConfigureAwait(false))
        {
            byte[]? existingBytes = null;
            var existingText = string.Empty;

            if (File.Exists(env.ConfigFilePath))
            {
                var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                    env.ConfigFilePath,
                    MaxConfigBytes,
                    cancellationToken).ConfigureAwait(false);
                if (!readOk)
                {
                    return WinRackResult.Fail<VfoxConfigDocument>(
                        WinRackErrorCode.ValidationFailed,
                        $"vfox config.yaml exceeds the {MaxConfigBytes} byte safety limit.");
                }

                existingBytes = bytes;
                var stripped = AtomicFileWriter.StripUtf8Bom(bytes);
                existingText = Utf8NoBom.GetString(stripped.Span);
            }

            var updatedYaml = UpsertProxySectionPreservingComments(existingText, enable, normalizedProxyUrl);
            var newBytes = Utf8NoBom.GetBytes(updatedYaml);

            var snapshotId = await TryRecordPreChangeSnapshotFromBytesAsync(
                env.ConfigFilePath,
                existingBytes,
                redactedSummary,
                cancellationToken).ConfigureAwait(false);

            var parentDir = Path.GetDirectoryName(env.ConfigFilePath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            await _atomicFileWriter.WriteAllBytesAsync(env.ConfigFilePath, newBytes, cancellationToken).ConfigureAwait(false);

            if (snapshotId is not null && _changeJournal is not null)
            {
                await _changeJournal.FinalizePostChangeStateAsync(snapshotId, cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteAuditBestEffortAsync(
            "vfox.config.syncProxy",
            redactedSummary,
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        return await LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string UpsertProxySectionPreservingComments(string existingYaml, bool enable, string? proxyUrl)
    {
        var lines = string.IsNullOrEmpty(existingYaml)
            ? []
            : existingYaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();

        // Trim single trailing empty sentinel produced when content ends with '\n'.
        var hadTrailingNewline = lines.Count > 0 && lines[^1].Length == 0;
        if (hadTrailingNewline)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var proxyHeaderIndex = FindTopLevelSectionHeaderIndex(lines, "proxy");
        var enableScalar = enable ? "true" : "false";
        var quotedUrl = $"\"{EscapeYamlDoubleQuoted(proxyUrl ?? string.Empty)}\"";

        if (proxyHeaderIndex < 0)
        {
            lines.Add("proxy:");
            lines.Add($"  enable: {enableScalar}");
            lines.Add($"  url: {quotedUrl}");
        }
        else
        {
            UpdateExistingProxySection(lines, proxyHeaderIndex, enableScalar, quotedUrl);
        }

        return string.Join('\n', lines) + '\n';
    }

    private static void UpdateExistingProxySection(
        List<string> lines,
        int proxyHeaderIndex,
        string enableScalar,
        string quotedUrl)
    {
        var sectionEndExclusive = FindSectionEndIndex(lines, proxyHeaderIndex + 1);
        var indent = DetectChildIndent(lines, proxyHeaderIndex + 1, sectionEndExclusive);

        var enableIndex = -1;
        var urlIndex = -1;
        var lastChildLineIndex = proxyHeaderIndex;

        for (var i = proxyHeaderIndex + 1; i < sectionEndExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            lastChildLineIndex = i;
            if (TryMatchChildKey(line, "enable"))
            {
                enableIndex = i;
                lines[i] = ReplaceScalarPreservingTrailingComment(line, "enable", enableScalar);
            }
            else if (TryMatchChildKey(line, "url"))
            {
                urlIndex = i;
                lines[i] = ReplaceScalarPreservingTrailingComment(line, "url", quotedUrl);
            }
        }

        // Handle inline empty object `proxy: {}` on header line by normalizing header to `proxy:`.
        var headerLine = lines[proxyHeaderIndex];
        var headerTrimmed = StripUnquotedInlineComment(headerLine, out var headerComment).TrimEnd();
        if (!headerTrimmed.Equals("proxy:", StringComparison.Ordinal))
        {
            lines[proxyHeaderIndex] = string.IsNullOrEmpty(headerComment)
                ? "proxy:"
                : $"proxy:{headerComment}";
        }

        var insertCursor = lastChildLineIndex + 1;
        if (enableIndex < 0)
        {
            lines.Insert(insertCursor, $"{indent}enable: {enableScalar}");
            insertCursor++;
            lastChildLineIndex = insertCursor - 1;
        }
        else
        {
            insertCursor = Math.Max(insertCursor, enableIndex + 1);
        }

        if (urlIndex < 0)
        {
            var urlInsertIndex = enableIndex >= 0 && lastChildLineIndex == enableIndex
                ? enableIndex + 1
                : insertCursor;
            lines.Insert(urlInsertIndex, $"{indent}url: {quotedUrl}");
        }
    }

    private static int FindTopLevelSectionHeaderIndex(List<string> lines, string sectionName)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var withoutComment = StripUnquotedInlineComment(line, out _).TrimEnd();
            if (withoutComment.StartsWith($"{sectionName}:", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindSectionEndIndex(List<string> lines, int startIndex)
    {
        for (var i = startIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
            {
                return i;
            }
        }

        return lines.Count;
    }

    private static string DetectChildIndent(List<string> lines, int startIndex, int endExclusive)
    {
        for (var i = startIndex; i < endExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var leadingCount = line.Length - trimmed.Length;
            if (leadingCount > 0)
            {
                return line[..leadingCount];
            }
        }

        return "  ";
    }

    private static bool TryMatchChildKey(string line, string keyName)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith(keyName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = trimmed[keyName.Length..].TrimStart();
        return rest.StartsWith(':');
    }

    private static string ReplaceScalarPreservingTrailingComment(string line, string keyName, string scalarValue)
    {
        var trimmedStart = line.TrimStart();
        var indent = line[..(line.Length - trimmedStart.Length)];
        _ = StripUnquotedInlineComment(line, out var trailingComment);

        var formatted = $"{indent}{keyName}: {scalarValue}";
        return string.IsNullOrEmpty(trailingComment)
            ? formatted
            : $"{formatted}{trailingComment}";
    }

    private static string StripUnquotedInlineComment(string line, out string trailingComment)
    {
        var inSingle = false;
        var inDouble = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (ch == '"' && !inSingle && (i == 0 || line[i - 1] != '\\'))
            {
                inDouble = !inDouble;
            }
            else if (ch == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                var contentPart = line[..i].TrimEnd();
                var commentStart = contentPart.Length;
                trailingComment = line[commentStart..];
                return contentPart;
            }
        }

        trailingComment = string.Empty;
        return line;
    }

    private static string EscapeYamlDoubleQuoted(string value)
        => value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static WinRackResult<string> ValidateAndNormalizeConfigValue(string canonicalKey, string? value)
    {
        if (canonicalKey.Equals("storage.sdkPath", StringComparison.Ordinal))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(value, out var normalizedSdkPath))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox storage.sdkPath must be a local drive-rooted directory path.");
            }

            return WinRackResult.Ok(normalizedSdkPath);
        }

        if (!VfoxCommandRunner.TryValidateToken(value, out var token))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                $"Configuration value for '{canonicalKey}' must be a valid non-empty token.");
        }

        if (canonicalKey.Equals("proxy.enable", StringComparison.Ordinal) ||
            canonicalKey.Equals("legacyVersionFile.enable", StringComparison.Ordinal))
        {
            if (token.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Ok("true");
            }

            if (token.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Ok("false");
            }

            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                $"Configuration key '{canonicalKey}' requires 'true' or 'false'.");
        }

        if (canonicalKey.Equals("path.mode", StringComparison.Ordinal))
        {
            return token.ToLowerInvariant() switch
            {
                "baseline" => WinRackResult.Ok("baseline"),
                "legacy" => WinRackResult.Ok("legacy"),
                "aggressive" => WinRackResult.Ok("aggressive"),
                _ => WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox path.mode must be one of: baseline, legacy, aggressive."),
            };
        }

        if (canonicalKey.Equals("legacyVersionFile.strategy", StringComparison.Ordinal))
        {
            return token.ToLowerInvariant() switch
            {
                "latest_installed" => WinRackResult.Ok("latest_installed"),
                "latest_available" => WinRackResult.Ok("latest_available"),
                "specified" => WinRackResult.Ok("specified"),
                _ => WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox legacyVersionFile.strategy must be one of: latest_installed, latest_available, specified."),
            };
        }

        if (canonicalKey.Equals("proxy.url", StringComparison.Ordinal) && !TryValidateProxyUrl(token))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                "vfox proxy.url must be a valid HTTP, HTTPS, or SOCKS URI.");
        }

        return WinRackResult.Ok(token);
    }

    private static bool IsScoopProxySentinel(string? value)
        => !string.IsNullOrWhiteSpace(value) && ScoopProxySentinels.Contains(value.Trim());

    private static bool ContainsProxyCredentials(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            return true;
        }

        return trimmed.Contains('@', StringComparison.Ordinal);
    }

    private static bool TryValidateProxyUrl(string candidate)
    {
        if (candidate.Any(static ch => char.IsControl(ch)) || candidate.IndexOfAny(['"', '\'', ' ']) >= 0)
        {
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        return (scheme is "http" or "https" or "socks5" or "socks5h" or "socks4" or "socks4a") &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static VfoxConfigDocument MapToDocument(string configPath, VfoxYamlRoot root)
    {
        var pathMode = ParsePathMode(root.Path?.Mode);
        var strategy = ParseLegacyStrategy(root.LegacyVersionFile?.Strategy);
        var preserve = NormalizeList(root.Path?.Preserve);
        var ignore = NormalizeList(root.Diagnostics?.Ignore);

        return new VfoxConfigDocument(
            ConfigFilePath: configPath,
            ConfigFileExists: true,
            StorageSdkPath: NullIfWhiteSpace(root.Storage?.SdkPath),
            ProxyEnable: root.Proxy?.Enable ?? false,
            ProxyUrl: NullIfWhiteSpace(root.Proxy?.Url),
            PathMode: pathMode,
            PathPreserve: preserve,
            LegacyVersionFileEnable: root.LegacyVersionFile?.Enable ?? true,
            LegacyVersionFileStrategy: strategy,
            RegistryAddress: NullIfWhiteSpace(root.Registry?.Address),
            DiagnosticsIgnore: ignore);
    }

    private static VfoxPathMode ParsePathMode(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "legacy" => VfoxPathMode.Legacy,
            "aggressive" => VfoxPathMode.Aggressive,
            _ => VfoxPathMode.Baseline,
        };

    private static VfoxLegacyVersionStrategy ParseLegacyStrategy(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "latest_available" => VfoxLegacyVersionStrategy.LatestAvailable,
            "specified" => VfoxLegacyVersionStrategy.Specified,
            _ => VfoxLegacyVersionStrategy.LatestInstalled,
        };

    private static string[] NormalizeList(List<string>? raw)
        => raw is null or { Count: 0 }
            ? []
            : raw.Where(static s => !string.IsNullOrWhiteSpace(s))
                .Select(static s => s.Trim())
                .ToArray();

    private static string? NullIfWhiteSpace(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static bool IsWhitespaceOrCommentsOnly(string text)
        => CommentOrWhitespaceOnlyRegex().IsMatch(text);

    private async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveEnvironmentPathsAsync(CancellationToken cancellationToken)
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

        return _pathResolver.ResolvePaths(settings);
    }

    private async ValueTask<string?> TryRecordPreChangeSnapshotAsync(
        string? configPath,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        if (_changeJournal is null || string.IsNullOrWhiteSpace(configPath))
        {
            return null;
        }

        byte[]? existingBytes = null;
        if (File.Exists(configPath))
        {
            var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                configPath,
                MaxConfigBytes,
                cancellationToken).ConfigureAwait(false);
            if (readOk)
            {
                existingBytes = bytes;
            }
        }

        return await TryRecordPreChangeSnapshotFromBytesAsync(
            configPath,
            existingBytes,
            sourceSummary,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<string?> TryRecordPreChangeSnapshotFromBytesAsync(
        string configPath,
        byte[]? existingBytes,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        if (_changeJournal is null)
        {
            return null;
        }

        var existedBefore = existingBytes is not null;
        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.YamlFile,
            Path.GetFullPath(configPath),
            RegistryKey: null,
            ValueName: null,
            ValueKind: null,
            ExistedBefore: existedBefore,
            PreviousContent: existedBefore ? Encoding.UTF8.GetString(existingBytes!) : null,
            PreviousHash: existedBefore ? FileChangeJournal.ComputeSha256Hex(existingBytes!) : null,
            PostChangeHash: null);

        var result = await _changeJournal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.TryGetSuccess(out var snapshot) ? snapshot.SnapshotId : null;
    }

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string redactedTarget,
        AuditOutcome outcome,
        WinRackErrorCode errorCode)
    {
        if (_auditLogWriter is null)
        {
            return;
        }

        try
        {
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    _lockManager.ProcessRole,
                    operation,
                    SensitiveDataRedactor.Redact(redactedTarget),
                    outcome,
                    errorCode,
                    Detail: null),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Audit log failures must not abort completed vfox configuration mutations.
        }
    }

    [GeneratedRegex(@"^(?:\s*(?:#[^\r\n]*)?(?:\r?\n|$))*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex CommentOrWhitespaceOnlyRegex();
}
