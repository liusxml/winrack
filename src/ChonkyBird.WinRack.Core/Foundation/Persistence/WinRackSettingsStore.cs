using System.Globalization;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Manages persistent <c>settings.json</c> with cross-process locking, corruption backup recovery,
/// forward-schema write protection, and optional <see cref="IChangeJournal"/> snapshots.
/// </summary>
public sealed class WinRackSettingsStore
{
    private const int MaxSettingsFileBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions IndentedOptions =
        new(FoundationJsonContext.Default.Options) { WriteIndented = true };

    private static readonly FoundationJsonContext IndentedJsonContext = new(IndentedOptions);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IChangeJournal? _changeJournal;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="WinRackSettingsStore"/>.
    /// </summary>
    /// <param name="pathProvider">Resolved WinRack path provider.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Settings"/>.</param>
    /// <param name="atomicFileWriter">Optional custom atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="changeJournal">Optional change journal for recording rollback snapshots on settings updates.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public WinRackSettingsStore(
        IWinRackPathProvider pathProvider,
        ICrossProcessLockManager lockManager,
        AtomicFileWriter? atomicFileWriter = null,
        IChangeJournal? changeJournal = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathProvider = pathProvider;
        _lockManager = lockManager;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _changeJournal = changeJournal;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Synchronously loads <c>settings.json</c> for early startup UI culture initialization.
    /// </summary>
    /// <returns>Loaded or recovered default settings, or a schema incompatibility error.</returns>
    public WinRackResult<SettingsLoadResult> LoadSync()
    {
        var settingsPath = _pathProvider.SettingsFilePath;
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok(new SettingsLoadResult(WinRackSettings.CreateDefault()));
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(settingsPath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return RecoverCorruptFile(settingsPath, "Settings file exceeded maximum allowed size.");
            }

            bytes = AtomicFileWriter.ReadAllBytesShared(settingsPath);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        return ParseOrRecoverSettings(bytes, settingsPath);
    }

    /// <summary>
    /// Asynchronously loads <c>settings.json</c>, backing up invalid JSON payloads to <c>settings.corrupt-*.bak</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Loaded or recovered default settings, or a schema incompatibility error.</returns>
    public async ValueTask<WinRackResult<SettingsLoadResult>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var settingsPath = _pathProvider.SettingsFilePath;
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok(new SettingsLoadResult(WinRackSettings.CreateDefault()));
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(settingsPath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return RecoverCorruptFile(settingsPath, "Settings file exceeded maximum allowed size.");
            }

            bytes = await AtomicFileWriter.ReadAllBytesSharedAsync(settingsPath, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        return ParseOrRecoverSettings(bytes, settingsPath);
    }

    /// <summary>
    /// Saves <paramref name="settings"/> atomically under <see cref="LockDomain.Settings"/>, blocking overwrites if an
    /// existing file uses <c>schemaVersion &gt; 1</c>.
    /// </summary>
    /// <param name="settings">Settings instance to persist.</param>
    /// <param name="recordSnapshot">Whether to record a pre-change snapshot when an <see cref="IChangeJournal"/> is configured.</param>
    /// <param name="sourceSummary">Optional snapshot source summary description.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The persisted normalized settings instance or structured failure.</returns>
    public async ValueTask<WinRackResult<WinRackSettings>> SaveAsync(
        WinRackSettings settings,
        bool recordSnapshot = true,
        string? sourceSummary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.SchemaVersion > WinRackSettings.CurrentSchemaVersion)
        {
            return WinRackResult.Fail<WinRackSettings>(
                WinRackErrorCode.UnsupportedSchemaVersion,
                $"Cannot save settings with unsupported schema version {settings.SchemaVersion}.");
        }

        if (settings.SchemaVersion != WinRackSettings.CurrentSchemaVersion)
        {
            return WinRackResult.Fail<WinRackSettings>(
                WinRackErrorCode.ValidationFailed,
                $"Settings schema version must equal {WinRackSettings.CurrentSchemaVersion}.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Settings,
            "settings.save",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<WinRackSettings>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var settingsPath = _pathProvider.SettingsFilePath;
            var diskCheck = CheckExistingDiskCompatibility(settingsPath, out var existingBytes);
            if (diskCheck.TryGetFailure(out var diskFailure))
            {
                return WinRackResult.Fail<WinRackSettings>(
                    diskFailure.Code,
                    diskFailure.Detail,
                    diskFailure.Parameters);
            }

            var normalized = NormalizeSettings(settings);
            var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, IndentedJsonContext.WinRackSettings);

            if (recordSnapshot && _changeJournal is not null)
            {
                var snapshotResult = await RecordSettingsSnapshotAsync(
                    settingsPath,
                    existingBytes,
                    serializedBytes,
                    sourceSummary ?? "Update WinRack settings",
                    cancellationToken).ConfigureAwait(false);
                if (snapshotResult.TryGetFailure(out var snapshotFailure))
                {
                    return WinRackResult.Fail<WinRackSettings>(
                        snapshotFailure.Code,
                        snapshotFailure.Detail,
                        snapshotFailure.Parameters);
                }
            }

            try
            {
                await _atomicFileWriter.WriteAllBytesAsync(settingsPath, serializedBytes, cancellationToken)
                    .ConfigureAwait(false);
                return WinRackResult.Ok(normalized);
            }
            catch (IOException ex)
            {
                return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }
    }

    /// <summary>
    /// Persists only window placement bounds under <see cref="LockDomain.Settings"/> without writing to <see cref="IChangeJournal"/>.
    /// </summary>
    /// <param name="placement">Window coordinates and maximized flag to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated settings document or structured failure.</returns>
    public async ValueTask<WinRackResult<WinRackSettings>> SaveWindowPlacementAsync(
        WindowPlacementRecord placement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(placement);

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Settings,
            "settings.save-window-placement",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<WinRackSettings>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var settingsPath = _pathProvider.SettingsFilePath;
            WinRackSettings currentSettings;

            if (File.Exists(settingsPath))
            {
                byte[] existingBytes;
                try
                {
                    existingBytes = await AtomicFileWriter.ReadAllBytesSharedAsync(settingsPath, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
                }

                var loadResult = ParseOrRecoverSettings(existingBytes, settingsPath);
                if (!loadResult.TryGetSuccess(out var loaded))
                {
                    loadResult.TryGetFailure(out var loadFailure);
                    return WinRackResult.Fail<WinRackSettings>(
                        loadFailure.Code,
                        loadFailure.Detail,
                        loadFailure.Parameters);
                }

                currentSettings = loaded.Settings;
            }
            else
            {
                currentSettings = WinRackSettings.CreateDefault();
            }

            var updated = NormalizeSettings(currentSettings with { WindowPlacement = placement });
            var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(updated, IndentedJsonContext.WinRackSettings);

            try
            {
                await _atomicFileWriter.WriteAllBytesAsync(settingsPath, serializedBytes, cancellationToken)
                    .ConfigureAwait(false);
                return WinRackResult.Ok(updated);
            }
            catch (IOException ex)
            {
                return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }
    }

    private async ValueTask<WinRackResult> RecordSettingsSnapshotAsync(
        string settingsPath,
        byte[]? existingBytes,
        byte[] newBytes,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        var existedBefore = existingBytes is not null;
        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.JsonFile,
            Path.GetFullPath(settingsPath),
            RegistryKey: null,
            ValueName: null,
            ValueKind: null,
            ExistedBefore: existedBefore,
            PreviousContent: existedBefore ? Encoding.UTF8.GetString(existingBytes!) : null,
            PreviousHash: existedBefore ? FileChangeJournal.ComputeSha256Hex(existingBytes!) : null,
            PostChangeHash: FileChangeJournal.ComputeSha256Hex(newBytes));

        var result = await _changeJournal!.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private WinRackResult<SettingsLoadResult> ParseOrRecoverSettings(byte[] utf8Bytes, string settingsPath)
    {
        if (utf8Bytes.Length == 0)
        {
            return RecoverCorruptFile(settingsPath, "Settings file was empty.");
        }

        try
        {
            var versionStatus = InspectSchemaVersion(utf8Bytes, out var detectedVersion);
            if (versionStatus == SchemaInspectionStatus.TooNew)
            {
                return BuildUnsupportedSchemaFailure<SettingsLoadResult>(detectedVersion);
            }

            if (versionStatus == SchemaInspectionStatus.Invalid)
            {
                return RecoverCorruptFile(settingsPath, "Settings file contains an invalid JSON object or schemaVersion.");
            }

            var parsed = JsonSerializer.Deserialize(utf8Bytes, FoundationJsonContext.Default.WinRackSettings);
            if (parsed is null || parsed.SchemaVersion <= 0)
            {
                return RecoverCorruptFile(settingsPath, "Settings file deserialized to null or non-positive schemaVersion.");
            }

            if (parsed.SchemaVersion > WinRackSettings.CurrentSchemaVersion)
            {
                return BuildUnsupportedSchemaFailure<SettingsLoadResult>(parsed.SchemaVersion);
            }

            return WinRackResult.Ok(new SettingsLoadResult(NormalizeSettings(parsed)));
        }
        catch (JsonException)
        {
            return RecoverCorruptFile(settingsPath, "Settings file contained malformed JSON.");
        }
    }

    private static WinRackResult CheckExistingDiskCompatibility(string settingsPath, out byte[]? existingBytes)
    {
        existingBytes = null;
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok();
        }

        try
        {
            existingBytes = AtomicFileWriter.ReadAllBytesShared(settingsPath);
            if (InspectSchemaVersion(existingBytes, out var diskVersion) == SchemaInspectionStatus.TooNew)
            {
                return BuildUnsupportedSchemaFailure(diskVersion);
            }

            return WinRackResult.Ok();
        }
        catch (JsonException)
        {
            // Existing malformed JSON can still be snapshotted and replaced cleanly.
            return WinRackResult.Ok();
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private WinRackResult<SettingsLoadResult> RecoverCorruptFile(string settingsPath, string reason)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? _pathProvider.DataRoot;
            var timestamp = _timeProvider.GetUtcNow().ToUniversalTime().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            var backupPath = Path.Combine(directory, $"settings.corrupt-{timestamp}.bak");
            var suffix = 1;
            while (File.Exists(backupPath))
            {
                backupPath = Path.Combine(directory, $"settings.corrupt-{timestamp}-{suffix}.bak");
                suffix++;
            }

            File.Move(settingsPath, backupPath, overwrite: false);
            return WinRackResult.Ok(new SettingsLoadResult(
                WinRackSettings.CreateDefault(),
                RecoveredFromCorruption: true,
                CorruptBackupPath: backupPath));
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(
                WinRackErrorCode.ConfigCorrupted,
                $"{reason} Failed to back up corrupt settings file: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(
                WinRackErrorCode.ConfigCorrupted,
                $"{reason} Failed to back up corrupt settings file: {ex.Message}");
        }
    }

    private static SchemaInspectionStatus InspectSchemaVersion(byte[] utf8Bytes, out long version)
    {
        version = WinRackSettings.CurrentSchemaVersion;

        using var document = JsonDocument.Parse(utf8Bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return SchemaInspectionStatus.Invalid;
        }

        if (!document.RootElement.TryGetProperty("schemaVersion", out var versionProp))
        {
            return SchemaInspectionStatus.Supported;
        }

        if (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt64(out version))
        {
            return SchemaInspectionStatus.Invalid;
        }

        if (version > WinRackSettings.CurrentSchemaVersion)
        {
            return SchemaInspectionStatus.TooNew;
        }

        return version <= 0 ? SchemaInspectionStatus.Invalid : SchemaInspectionStatus.Supported;
    }

    private static WinRackSettings NormalizeSettings(WinRackSettings settings)
        => settings with { DismissedCheckupRuleIds = settings.DismissedCheckupRuleIds ?? [] };

    private static WinRackResult BuildUnsupportedSchemaFailure(long version)
        => WinRackResult.Fail(
            WinRackErrorCode.UnsupportedSchemaVersion,
            $"Settings file schema version {version} is newer than supported version {WinRackSettings.CurrentSchemaVersion}.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["foundSchemaVersion"] = version.ToString(CultureInfo.InvariantCulture),
                ["supportedSchemaVersion"] = WinRackSettings.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture),
            });

    private static WinRackResult<T> BuildUnsupportedSchemaFailure<T>(long version)
    {
        var failure = BuildUnsupportedSchemaFailure(version);
        failure.TryGetFailure(out var typedFailure);
        return WinRackResult.Fail<T>(typedFailure.Code, typedFailure.Detail, typedFailure.Parameters);
    }

    private enum SchemaInspectionStatus
    {
        Supported = 0,
        Invalid = 1,
        TooNew = 2,
    }
}
