using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.Core.Scoop.Config;

/// <summary>
/// Identifies the JSON value representation written to Scoop's <c>config.json</c>.
/// </summary>
public enum ScoopConfigValueKind
{
    /// <summary>
    /// JSON boolean value.
    /// </summary>
    Boolean = 0,

    /// <summary>
    /// JSON numeric value.
    /// </summary>
    Number = 1,

    /// <summary>
    /// JSON text value.
    /// </summary>
    Text = 2,

    /// <summary>
    /// Removes the target key from <c>config.json</c>.
    /// </summary>
    Remove = 3,
}

/// <summary>
/// Represents a typed Scoop configuration mutation value without runtime serialization reflection.
/// </summary>
public sealed record ScoopConfigValue
{
    private ScoopConfigValue(
        ScoopConfigValueKind kind,
        bool booleanValue,
        int intValue,
        string? stringValue)
    {
        Kind = kind;
        BooleanValue = booleanValue;
        IntValue = intValue;
        StringValue = stringValue;
    }

    /// <summary>
    /// Gets the JSON value kind.
    /// </summary>
    public ScoopConfigValueKind Kind { get; }

    /// <summary>
    /// Gets the boolean payload when <see cref="Kind"/> is <see cref="ScoopConfigValueKind.Boolean"/>.
    /// </summary>
    public bool BooleanValue { get; }

    /// <summary>
    /// Gets the numeric payload when <see cref="Kind"/> is <see cref="ScoopConfigValueKind.Number"/>.
    /// </summary>
    public int IntValue { get; }

    /// <summary>
    /// Gets the text payload when <see cref="Kind"/> is <see cref="ScoopConfigValueKind.Text"/>.
    /// </summary>
    public string? StringValue { get; }

    /// <summary>
    /// Creates a boolean configuration value.
    /// </summary>
    /// <param name="value">Boolean value.</param>
    /// <returns>Configured value wrapper.</returns>
    public static ScoopConfigValue FromBoolean(bool value)
        => new(ScoopConfigValueKind.Boolean, value, 0, null);

    /// <summary>
    /// Creates an integer configuration value.
    /// </summary>
    /// <param name="value">Integer value.</param>
    /// <returns>Configured value wrapper.</returns>
    public static ScoopConfigValue FromInt32(int value)
        => new(ScoopConfigValueKind.Number, false, value, null);

    /// <summary>
    /// Creates a text configuration value.
    /// </summary>
    /// <param name="value">String value.</param>
    /// <returns>Configured value wrapper.</returns>
    public static ScoopConfigValue FromString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(ScoopConfigValueKind.Text, false, 0, value);
    }

    /// <summary>
    /// Gets a sentinel indicating the target key should be removed.
    /// </summary>
    public static ScoopConfigValue Remove { get; } = new(ScoopConfigValueKind.Remove, false, 0, null);
}

/// <summary>
/// Read-only view of WinRack-managed Scoop configuration keys in <c>~/.config/scoop/config.json</c>.
/// </summary>
/// <param name="ConfigFilePath">Resolved local path to Scoop's <c>config.json</c>.</param>
/// <param name="FileExists">Whether <c>config.json</c> exists on disk.</param>
/// <param name="Aria2Enabled">Value of <c>aria2-enabled</c>.</param>
/// <param name="Aria2WarningEnabled">Value of <c>aria2-warning-enabled</c>.</param>
/// <param name="Aria2Split">Value of <c>aria2-split</c>.</param>
/// <param name="Aria2MaxConnectionPerServer">Value of <c>aria2-max-connection-per-server</c>.</param>
/// <param name="Aria2MinSplitSize">Value of <c>aria2-min-split-size</c>.</param>
/// <param name="UseLessMsi">Value of <c>use_lessmsi</c>.</param>
/// <param name="UseExternal7Zip">Value of <c>use_external_7zip</c>.</param>
/// <param name="Proxy">Configured upstream Scoop <c>proxy</c> string, if any.</param>
/// <param name="RootPath">Configured upstream Scoop <c>root_path</c> string, if any.</param>
/// <param name="UseIsolatedPath">Value of <c>use_isolated_path</c> (boolean or non-empty custom variable name).</param>
/// <param name="UseSqliteCache">Value of <c>use_sqlite_cache</c>.</param>
/// <param name="ShowUpdateLog">Value of <c>show_update_log</c>.</param>
/// <param name="AutostashOnConflict">Value of <c>autostash_on_conflict</c>.</param>
/// <param name="CatStyle">Value of <c>cat_style</c>, if configured.</param>
/// <param name="GlobalPath">Configured upstream Scoop <c>global_path</c> string (read-only), if any.</param>
/// <param name="UseGitHistory">Value of <c>use_git_history</c> (Scoop v0.6.0 default: <see langword="true"/>).</param>
/// <param name="Aria2FallbackEnabled">Value of <c>aria2-fallback-enabled</c> (Scoop v0.6.0 default: <see langword="true"/>).</param>
public sealed record ScoopConfigSnapshot(
    string ConfigFilePath,
    bool FileExists,
    bool? Aria2Enabled,
    bool? Aria2WarningEnabled,
    int? Aria2Split,
    int? Aria2MaxConnectionPerServer,
    string? Aria2MinSplitSize,
    bool? UseLessMsi,
    bool? UseExternal7Zip,
    string? Proxy,
    string? RootPath,
    bool? UseIsolatedPath = null,
    bool? UseSqliteCache = null,
    bool? ShowUpdateLog = null,
    bool? AutostashOnConflict = null,
    string? CatStyle = null,
    string? GlobalPath = null,
    bool? UseGitHistory = null,
    bool? Aria2FallbackEnabled = null);

/// <summary>
/// Manages reflection-free reads and locked, snapshot-journaled updates to Scoop's <c>config.json</c>
/// (<c>aria2-*</c>, <c>use_lessmsi</c>, <c>use_external_7zip</c>, <c>use_isolated_path</c>, <c>use_sqlite_cache</c>,
/// <c>show_update_log</c>, <c>autostash_on_conflict</c>, <c>use_git_history</c>, <c>cat_style</c>) while preserving all unknown keys.
/// </summary>
public sealed class ScoopConfigStore
{
    private const int MaxConfigBytes = 1024 * 1024;
    private static readonly JsonDocumentOptions LenientDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    private static readonly JsonNodeOptions NodeOptions = new()
    {
        // Preserve unrelated case-distinct keys intact; managed Scoop keys use explicit case-insensitive helpers.
        PropertyNameCaseInsensitive = false,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IScoopPathResolver _pathResolver;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IChangeJournal? _changeJournal;
    private readonly ScoopFileWatcher? _fileWatcher;

    /// <summary>
    /// Initializes a new <see cref="ScoopConfigStore"/>.
    /// </summary>
    /// <param name="pathResolver">Scoop path resolver locating <c>config.json</c>.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Scoop"/>.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="changeJournal">Optional change journal for recording rollback snapshots.</param>
    /// <param name="fileWatcher">Optional file watcher suppressed during WinRack's own mutations.</param>
    public ScoopConfigStore(
        IScoopPathResolver pathResolver,
        ICrossProcessLockManager lockManager,
        AtomicFileWriter? atomicFileWriter = null,
        IChangeJournal? changeJournal = null,
        ScoopFileWatcher? fileWatcher = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathResolver = pathResolver;
        _lockManager = lockManager;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _changeJournal = changeJournal;
        _fileWatcher = fileWatcher;
    }

    /// <summary>
    /// Reads the current Scoop <c>config.json</c> into an immutable <see cref="ScoopConfigSnapshot"/>.
    /// </summary>
    /// <returns>Parsed config snapshot, empty defaults when absent, or <see cref="WinRackErrorCode.ConfigCorrupted"/> if malformed.</returns>
    public WinRackResult<ScoopConfigSnapshot> ReadConfig()
    {
        var rawPath = _pathResolver.GetScoopConfigFilePath();
        if (!LocalPathGuard.TryNormalizeLocalPath(rawPath, out var configPath))
        {
            return WinRackResult.Fail<ScoopConfigSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Resolved Scoop config.json path is outside local drives.");
        }

        if (!File.Exists(configPath))
        {
            return WinRackResult.Ok(CreateEmptySnapshot(configPath, fileExists: false));
        }

        var parseResult = TryReadJsonObject(configPath, out _, out var obj);
        if (parseResult.TryGetFailure(out var parseFailure))
        {
            return WinRackResult.Fail<ScoopConfigSnapshot>(
                parseFailure.Code,
                parseFailure.Detail,
                parseFailure.Parameters);
        }

        return WinRackResult.Ok(ExtractSnapshot(configPath, fileExists: true, obj!));
    }

    /// <summary>
    /// Updates specific keys inside Scoop's <c>config.json</c> under <see cref="LockDomain.Scoop"/>,
    /// recording a pre-change <see cref="ChangeSnapshot"/> when <see cref="IChangeJournal"/> is configured.
    /// Refuses mutations to <c>root_path</c> and <c>global_path</c> so WinRack never overwrites upstream Scoop storage paths.
    /// </summary>
    /// <param name="updates">Key/value pairs to apply or remove.</param>
    /// <param name="sourceSummary">Optional human-readable snapshot summary.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public ValueTask<WinRackResult<ScoopConfigSnapshot>> UpdateValuesAsync(
        IReadOnlyDictionary<string, ScoopConfigValue> updates,
        string? sourceSummary = null,
        CancellationToken cancellationToken = default)
        => UpdateValuesAsync(updates, sourceSummary, ChangeTrigger.CheckupBaseline, cancellationToken);

    /// <summary>
    /// Updates specific keys inside Scoop's <c>config.json</c> under <see cref="LockDomain.Scoop"/>,
    /// recording a pre-change <see cref="ChangeSnapshot"/> tagged with <paramref name="trigger"/>.
    /// Refuses mutations to <c>root_path</c> and <c>global_path</c> so WinRack never overwrites upstream Scoop storage paths.
    /// </summary>
    /// <param name="updates">Key/value pairs to apply or remove.</param>
    /// <param name="sourceSummary">Optional human-readable snapshot summary.</param>
    /// <param name="trigger">Change journal trigger associated with the mutation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public async ValueTask<WinRackResult<ScoopConfigSnapshot>> UpdateValuesAsync(
        IReadOnlyDictionary<string, ScoopConfigValue> updates,
        string? sourceSummary,
        ChangeTrigger trigger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        cancellationToken.ThrowIfCancellationRequested();

        if (updates.Count == 0)
        {
            return ReadConfig();
        }

        foreach (var pair in updates)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                return WinRackResult.Fail<ScoopConfigSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    "Scoop config key cannot be empty.");
            }

            if (string.Equals(pair.Key.Trim(), "root_path", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pair.Key.Trim(), "global_path", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Fail<ScoopConfigSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Modifying upstream Scoop '{pair.Key.Trim()}' is prohibited by WinRack upstream preservation policy.");
            }

            if (pair.Value is null)
            {
                return WinRackResult.Fail<ScoopConfigSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Config update value for '{pair.Key}' cannot be null.");
            }
        }

        var rawPath = _pathResolver.GetScoopConfigFilePath();
        if (!LocalPathGuard.TryNormalizeLocalPath(rawPath, out var configPath))
        {
            return WinRackResult.Fail<ScoopConfigSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Resolved Scoop config.json path is outside local drives.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Scoop,
            "scoop.config.update",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ScoopConfigSnapshot>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        using (_fileWatcher?.EnterWriteSuppression())
        {
            byte[]? existingBytes = null;
            var existedBefore = File.Exists(configPath);
            JsonObject rootObject;

            if (existedBefore)
            {
                var loadResult = TryReadJsonObject(configPath, out existingBytes, out var parsedObj);
                if (loadResult.TryGetFailure(out var loadFailure))
                {
                    return WinRackResult.Fail<ScoopConfigSnapshot>(
                        loadFailure.Code,
                        loadFailure.Detail,
                        loadFailure.Parameters);
                }

                rootObject = parsedObj!;
            }
            else
            {
                rootObject = [];
            }

            foreach (var (rawKey, value) in updates)
            {
                var key = rawKey.Trim();
                ApplyConfigValue(rootObject, key, value);
            }

            var updatedBytes = SerializeJsonObject(rootObject);
            if (updatedBytes.Length > MaxConfigBytes)
            {
                return WinRackResult.Fail<ScoopConfigSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Updated Scoop config.json exceeds the {MaxConfigBytes} byte safety limit.");
            }

            if (_changeJournal is not null)
            {
                // Preserve exact UTF-8 BOM bytes when present so restored bytes match PreviousHash cleanly.
                var previousContent = existingBytes is not null
                    ? Encoding.UTF8.GetString(existingBytes)
                    : null;
                var previousHash = existingBytes is not null
                    ? FileChangeJournal.ComputeSha256Hex(existingBytes)
                    : null;
                var postChangeHash = FileChangeJournal.ComputeSha256Hex(updatedBytes);

                var entry = new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    configPath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    existedBefore,
                    previousContent,
                    previousHash,
                    postChangeHash);

                var snapResult = await _changeJournal.RecordSnapshotAsync(
                    trigger,
                    sourceSummary ?? "Update Scoop configuration",
                    [entry],
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (snapResult.TryGetFailure(out var snapFailure))
                {
                    return WinRackResult.Fail<ScoopConfigSnapshot>(
                        snapFailure.Code,
                        snapFailure.Detail,
                        snapFailure.Parameters);
                }
            }

            try
            {
                await _atomicFileWriter.WriteAllBytesAsync(configPath, updatedBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return WinRackResult.Fail<ScoopConfigSnapshot>(WinRackErrorCode.GeneralError, ex.Message);
            }

            return WinRackResult.Ok(ExtractSnapshot(configPath, fileExists: true, rootObject));
        }
    }

    /// <summary>
    /// Default connection/split tier applied by <see cref="ApplyAria2BaselineAsync(CancellationToken)"/>.
    /// </summary>
    public const int DefaultAria2Split = 8;

    /// <summary>
    /// Applies WinRack's recommended <c>aria2</c> acceleration baseline settings (<c>aria2-split=8</c>) to <c>config.json</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public ValueTask<WinRackResult<ScoopConfigSnapshot>> ApplyAria2BaselineAsync(
        CancellationToken cancellationToken = default)
        => ApplyAria2BaselineAsync(DefaultAria2Split, cancellationToken);

    /// <summary>
    /// Applies WinRack's recommended <c>aria2</c> acceleration settings with an explicit supported split tier (<c>5</c>, <c>8</c>, or <c>16</c>).
    /// </summary>
    /// <param name="splitCount">Supported connection split tier (<c>5</c>, <c>8</c>, or <c>16</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public ValueTask<WinRackResult<ScoopConfigSnapshot>> ApplyAria2BaselineAsync(
        int splitCount,
        CancellationToken cancellationToken = default)
    {
        if (splitCount is not (5 or 8 or 16))
        {
            return ValueTask.FromResult(WinRackResult.Fail<ScoopConfigSnapshot>(
                WinRackErrorCode.ValidationFailed,
                $"Unsupported Scoop aria2 split tier '{splitCount}'. Supported values are 5, 8, and 16."));
        }

        var updates = new Dictionary<string, ScoopConfigValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["aria2-enabled"] = ScoopConfigValue.FromBoolean(true),
            ["aria2-warning-enabled"] = ScoopConfigValue.FromBoolean(false),
            ["aria2-split"] = ScoopConfigValue.FromInt32(splitCount),
            ["aria2-max-connection-per-server"] = ScoopConfigValue.FromInt32(splitCount),
            ["aria2-min-split-size"] = ScoopConfigValue.FromString("1M"),
        };

        return UpdateValuesAsync(updates, $"Enable Scoop aria2 multi-connection baseline (split={splitCount})", cancellationToken);
    }

    /// <summary>
    /// Applies Scoop's recommended usability polish settings (<c>use_isolated_path</c>, <c>use_sqlite_cache</c>,
    /// <c>show_update_log</c>, and <c>autostash_on_conflict</c>) to <c>config.json</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public ValueTask<WinRackResult<ScoopConfigSnapshot>> ApplyScoopPolishBaselineAsync(
        CancellationToken cancellationToken = default)
    {
        var updates = new Dictionary<string, ScoopConfigValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["use_isolated_path"] = ScoopConfigValue.FromBoolean(true),
            ["use_sqlite_cache"] = ScoopConfigValue.FromBoolean(true),
            ["show_update_log"] = ScoopConfigValue.FromBoolean(false),
            ["autostash_on_conflict"] = ScoopConfigValue.FromBoolean(true),
        };

        return UpdateValuesAsync(updates, "Apply Scoop recommended usability polish settings", cancellationToken);
    }

    /// <summary>
    /// Updates Scoop's archive extraction helper flags (<c>use_lessmsi</c> and <c>use_external_7zip</c>).
    /// </summary>
    /// <param name="useLessMsi">Desired value for <c>use_lessmsi</c>.</param>
    /// <param name="useExternal7Zip">Desired value for <c>use_external_7zip</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="ScoopConfigSnapshot"/> or structured failure.</returns>
    public ValueTask<WinRackResult<ScoopConfigSnapshot>> ApplyExtractToolsConfigAsync(
        bool useLessMsi = true,
        bool useExternal7Zip = false,
        CancellationToken cancellationToken = default)
    {
        var updates = new Dictionary<string, ScoopConfigValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["use_lessmsi"] = ScoopConfigValue.FromBoolean(useLessMsi),
            ["use_external_7zip"] = ScoopConfigValue.FromBoolean(useExternal7Zip),
        };

        return UpdateValuesAsync(updates, "Configure Scoop extraction tools (use_lessmsi / use_external_7zip)", cancellationToken);
    }

    private static WinRackResult TryReadJsonObject(
        string configPath,
        out byte[]? rawBytes,
        out JsonObject? jsonObject)
    {
        rawBytes = null;
        jsonObject = null;

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(configPath, MaxConfigBytes, out var bytes))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    $"Scoop config.json exceeds the {MaxConfigBytes} byte safety limit.");
            }

            rawBytes = bytes;
            var stripped = AtomicFileWriter.StripUtf8Bom(bytes);
            if (stripped.Length == 0)
            {
                return WinRackResult.Fail(WinRackErrorCode.ConfigCorrupted, "Scoop config.json is empty.");
            }

            _ = StrictUtf8.GetCharCount(stripped.Span);
            var node = JsonNode.Parse(stripped.Span, NodeOptions, LenientDocumentOptions);
            if (node is not JsonObject obj)
            {
                return WinRackResult.Fail(WinRackErrorCode.ConfigCorrupted, "Scoop config.json root must be a JSON object.");
            }

            jsonObject = obj;
            return WinRackResult.Ok();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            return WinRackResult.Fail(WinRackErrorCode.ConfigCorrupted, $"Malformed Scoop config.json: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static void ApplyConfigValue(JsonObject obj, string key, ScoopConfigValue value)
    {
        // Remove any existing case-variant property before setting so casing stays canonical without duplicates.
        RemoveCaseInsensitive(obj, key);

        switch (value.Kind)
        {
            case ScoopConfigValueKind.Boolean:
                obj[key] = JsonValue.Create(value.BooleanValue);
                break;

            case ScoopConfigValueKind.Number:
                obj[key] = JsonValue.Create(value.IntValue);
                break;

            case ScoopConfigValueKind.Text:
                obj[key] = JsonValue.Create(value.StringValue);
                break;

            case ScoopConfigValueKind.Remove:
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "Unsupported ScoopConfigValueKind.");
        }
    }

    private static void RemoveCaseInsensitive(JsonObject obj, string key)
    {
        var keysToRemove = obj
            .Select(static pair => pair.Key)
            .Where(existingKey => string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var existingKey in keysToRemove)
        {
            obj.Remove(existingKey);
        }
    }

    private static byte[] SerializeJsonObject(JsonObject rootObject)
    {
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory, new JsonWriterOptions { Indented = true }))
        {
            rootObject.WriteTo(writer);
        }

        memory.WriteByte((byte)'\n');
        return memory.ToArray();
    }

    private static ScoopConfigSnapshot CreateEmptySnapshot(string configPath, bool fileExists)
        => new(configPath, fileExists, null, null, null, null, null, null, null, null, null);

    private static ScoopConfigSnapshot ExtractSnapshot(string configPath, bool fileExists, JsonObject obj)
        => new(
            configPath,
            fileExists,
            Aria2Enabled: TryReadBoolean(obj, "aria2-enabled"),
            Aria2WarningEnabled: TryReadBoolean(obj, "aria2-warning-enabled"),
            Aria2Split: TryReadInt32(obj, "aria2-split"),
            Aria2MaxConnectionPerServer: TryReadInt32(obj, "aria2-max-connection-per-server"),
            Aria2MinSplitSize: TryReadString(obj, "aria2-min-split-size"),
            UseLessMsi: TryReadBoolean(obj, "use_lessmsi"),
            UseExternal7Zip: TryReadBoolean(obj, "use_external_7zip"),
            Proxy: TryReadString(obj, "proxy"),
            RootPath: TryReadString(obj, "root_path"),
            UseIsolatedPath: TryReadIsolatedPath(obj),
            UseSqliteCache: TryReadBoolean(obj, "use_sqlite_cache"),
            ShowUpdateLog: TryReadBoolean(obj, "show_update_log"),
            AutostashOnConflict: TryReadBoolean(obj, "autostash_on_conflict"),
            CatStyle: TryReadString(obj, "cat_style"),
            GlobalPath: TryReadString(obj, "global_path"),
            UseGitHistory: TryReadBoolean(obj, "use_git_history"),
            Aria2FallbackEnabled: TryReadBoolean(obj, "aria2-fallback-enabled"));

    private static bool? TryReadIsolatedPath(JsonObject obj)
    {
        if (!TryGetPropertyIgnoreCase(obj, "use_isolated_path", out var node) || node is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<bool>(out var b))
        {
            return b;
        }

        if (val.TryGetValue<string>(out var s))
        {
            if (bool.TryParse(s, out var parsed))
            {
                return parsed;
            }

            return !string.IsNullOrWhiteSpace(s);
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? node)
    {
        var match = obj.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase));
        if (match.Key is not null)
        {
            node = match.Value;
            return true;
        }

        node = null;
        return false;
    }

    private static bool? TryReadBoolean(JsonObject obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var node) || node is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<bool>(out var b))
        {
            return b;
        }

        if (val.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? TryReadInt32(JsonObject obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var node) || node is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (val.TryGetValue<string>(out var s) &&
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? TryReadString(JsonObject obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var node) &&
           node is JsonValue val &&
           val.TryGetValue<string>(out var text)
            ? text
            : null;
}
