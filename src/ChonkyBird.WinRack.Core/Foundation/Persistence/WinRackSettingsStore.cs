using System.Globalization;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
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
                return BuildOversizedSettingsFailure<SettingsLoadResult>(info.Length);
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

        var initialParse = TryParseSettingsBytes(bytes);
        if (initialParse.Status == SettingsParseStatus.Corrupt)
        {
            return RecoverCorruptWithLockSync(settingsPath, initialParse.Reason!);
        }

        return initialParse.Result ?? WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, initialParse.Reason ?? "Invalid settings.");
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
                return BuildOversizedSettingsFailure<SettingsLoadResult>(info.Length);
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

        var initialParse = TryParseSettingsBytes(bytes);
        if (initialParse.Status == SettingsParseStatus.Corrupt)
        {
            return await RecoverCorruptWithLockAsync(settingsPath, initialParse.Reason!, cancellationToken)
                .ConfigureAwait(false);
        }

        return initialParse.Result ?? WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, initialParse.Reason ?? "Invalid settings.");
    }

    /// <summary>
    /// Reads <c>settings.json</c> strictly read-only without acquiring <see cref="LockDomain.Settings"/> and without
    /// backing up or moving corrupted files. Intended for read-only diagnostics and bundle export.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Loaded settings (or default settings when the file is absent), or <see cref="WinRackErrorCode.ConfigCorrupted"/>
    /// / <see cref="WinRackErrorCode.UnsupportedSchemaVersion"/> without modifying disk state.
    /// </returns>
    public ValueTask<WinRackResult<SettingsLoadResult>> LoadReadOnlyNoRepairAsync(
        CancellationToken cancellationToken = default)
        => LoadReadOnlyNoRepairFromPathAsync(_pathProvider.SettingsFilePath, cancellationToken);

    internal static async ValueTask<WinRackResult<SettingsLoadResult>> LoadReadOnlyNoRepairFromPathAsync(
        string? settingsPath,
        CancellationToken cancellationToken = default)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(settingsPath, out var safePath))
        {
            return WinRackResult.Fail<SettingsLoadResult>(
                WinRackErrorCode.ValidationFailed,
                "Settings file path is outside local drives.");
        }

        if (!File.Exists(safePath))
        {
            return WinRackResult.Ok(new SettingsLoadResult(WinRackSettings.CreateDefault()));
        }

        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                safePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            using var memory = new MemoryStream();
            var buffer = new byte[4096];
            while (memory.Length <= MaxSettingsFileBytes)
            {
                var maxRead = (int)Math.Min(buffer.Length, (MaxSettingsFileBytes + 1) - memory.Length);
                var readCount = await stream.ReadAsync(buffer.AsMemory(0, maxRead), cancellationToken).ConfigureAwait(false);
                if (readCount == 0)
                {
                    break;
                }

                await memory.WriteAsync(buffer.AsMemory(0, readCount), cancellationToken).ConfigureAwait(false);
            }

            if (memory.Length > MaxSettingsFileBytes)
            {
                return BuildOversizedSettingsFailure<SettingsLoadResult>(memory.Length);
            }

            bytes = memory.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.Cancelled, "Settings read was cancelled.");
        }
        catch (FileNotFoundException)
        {
            return WinRackResult.Ok(new SettingsLoadResult(WinRackSettings.CreateDefault()));
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        var parsed = TryParseSettingsBytes(bytes);
        if (parsed.Status == SettingsParseStatus.Corrupt)
        {
            return WinRackResult.Fail<SettingsLoadResult>(
                WinRackErrorCode.ConfigCorrupted,
                parsed.Reason ?? "Settings file is corrupted.");
        }

        return parsed.Result ?? WinRackResult.Fail<SettingsLoadResult>(
            WinRackErrorCode.ConfigCorrupted,
            parsed.Reason ?? "Invalid settings.");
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

        var normalized = NormalizeSettings(settings);
        var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, IndentedJsonContext.WinRackSettings);
        if (serializedBytes.Length > MaxSettingsFileBytes)
        {
            return BuildOversizedSettingsFailure<WinRackSettings>(serializedBytes.Length);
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
            var diskCheck = PrepareExistingDiskForSaveUnderLock(settingsPath, out var existingBytes, out var pendingCorruptReason);
            if (diskCheck.TryGetFailure(out var diskFailure))
            {
                return WinRackResult.Fail<WinRackSettings>(
                    diskFailure.Code,
                    diskFailure.Detail,
                    diskFailure.Parameters);
            }

            try
            {
                if (recordSnapshot && _changeJournal is not null)
                {
                    var snapshotResult = await RecordSettingsSnapshotAsync(
                        settingsPath,
                        existingBytes,
                        serializedBytes,
                        sourceSummary ?? "Update WinRack settings",
                        ChangeTrigger.Settings,
                        cancellationToken).ConfigureAwait(false);
                    if (snapshotResult.TryGetFailure(out var snapshotFailure))
                    {
                        return WinRackResult.Fail<WinRackSettings>(
                            snapshotFailure.Code,
                            snapshotFailure.Detail,
                            snapshotFailure.Parameters);
                    }
                }

                if (pendingCorruptReason is not null)
                {
                    var backupResult = RecoverCorruptFileUnderLock(settingsPath, pendingCorruptReason, copyOnly: true);
                    if (backupResult.TryGetFailure(out var backupFailure))
                    {
                        return WinRackResult.Fail<WinRackSettings>(
                            backupFailure.Code,
                            backupFailure.Detail,
                            backupFailure.Parameters);
                    }
                }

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
    /// Persists user preference fields atomically under <see cref="LockDomain.Settings"/> while preserving
    /// concurrent edits such as dismissed Checkup rules and saved window placement, and recording a
    /// <see cref="IChangeJournal"/> rollback snapshot.
    /// </summary>
    /// <param name="theme">Selected WinRack theme preference.</param>
    /// <param name="language">Selected WinRack UI language preference.</param>
    /// <param name="customScoopRoot">Optional custom Scoop root directory override.</param>
    /// <param name="sourceSummary">Optional snapshot source summary description.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated normalized settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> UpdatePreferencesAsync(
        WinRackTheme theme,
        WinRackLanguage language,
        string? customScoopRoot,
        string? sourceSummary = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedCustomRoot = string.IsNullOrWhiteSpace(customScoopRoot)
            ? null
            : customScoopRoot.Trim();

        return MutateSettingsUnderLockAsync(
            "settings.update-preferences",
            current => current with
            {
                Theme = theme,
                Language = language,
                CustomScoopRoot = normalizedCustomRoot,
            },
            recordSnapshot: true,
            sourceSummary: sourceSummary ?? "Update WinRack preferences",
            cancellationToken);
    }

    /// <summary>
    /// Updates only <see cref="WinRackSettings.CustomVfoxHome"/> atomically under <see cref="LockDomain.Settings"/>,
    /// preserving concurrent edits such as <see cref="WinRackSettings.WindowPlacement"/> and theme preferences while
    /// recording a <see cref="IChangeJournal"/> rollback snapshot.
    /// </summary>
    /// <param name="customVfoxHome">Optional custom <c>vfox</c> home directory path, or <see langword="null"/> to clear.</param>
    /// <param name="sourceSummary">Optional snapshot source summary description.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated normalized settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> UpdateCustomVfoxHomeAsync(
        string? customVfoxHome,
        string? sourceSummary = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedCustomHome = string.IsNullOrWhiteSpace(customVfoxHome)
            ? null
            : customVfoxHome.Trim();

        return MutateSettingsUnderLockAsync(
            "settings.update-custom-vfox-home",
            current => current with { CustomVfoxHome = normalizedCustomHome },
            recordSnapshot: true,
            sourceSummary: sourceSummary ?? (normalizedCustomHome is null
                ? "Clear custom vfox home path"
                : "Update custom vfox home path"),
            cancellationToken);
    }

    /// <summary>
    /// Persists only window placement bounds under <see cref="LockDomain.Settings"/> without writing to <see cref="IChangeJournal"/>.
    /// </summary>
    /// <param name="placement">Window coordinates and maximized flag to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> SaveWindowPlacementAsync(
        WindowPlacementRecord placement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(placement);

        return MutateSettingsUnderLockAsync(
            "settings.save-window-placement",
            current => current with { WindowPlacement = placement },
            recordSnapshot: false,
            sourceSummary: null,
            cancellationToken,
            skipIfPlacementUnchanged: true);
    }

    /// <summary>
    /// Atomically updates Checkup baseline dismissal state under a single <see cref="LockDomain.Settings"/> lock,
    /// preserving concurrent edits such as <see cref="WinRackSettings.WindowPlacement"/> and custom paths.
    /// </summary>
    /// <param name="canonicalRuleId">Canonical baseline rule ID.</param>
    /// <param name="dismissed">Whether the rule should be dismissed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> SetCheckupRuleDismissedAsync(
        string canonicalRuleId,
        bool dismissed,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRuleId);
        var trimmedId = canonicalRuleId.Trim();

        return MutateSettingsUnderLockAsync(
            "settings.set-checkup-dismissed",
            current =>
            {
                var updatedIds = current.DismissedCheckupRuleIds
                    .Where(existing => !string.Equals(existing, trimmedId, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (dismissed)
                {
                    updatedIds.Add(trimmedId);
                }

                updatedIds.Sort(StringComparer.OrdinalIgnoreCase);
                return current with { DismissedCheckupRuleIds = updatedIds };
            },
            recordSnapshot: true,
            sourceSummary: dismissed
                ? $"Dismiss checkup baseline rule {trimmedId}"
                : $"Restore checkup baseline rule {trimmedId}",
            cancellationToken);
    }

    /// <summary>
    /// Updates the persisted classic Explorer context menu preference in <c>settings.json</c>.
    /// </summary>
    /// <param name="enabled">Whether the classic context menu verb is enabled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> SetClassicContextMenuEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        return MutateSettingsUnderLockAsync(
            "settings.set-classic-context-menu",
            current => current with { EnableClassicContextMenu = enabled },
            recordSnapshot: true,
            sourceSummary: enabled
                ? "Enable classic Explorer context menu preference"
                : "Disable classic Explorer context menu preference",
            cancellationToken);
    }

    /// <summary>
    /// Atomically updates <see cref="WinRackSettings.HasCompletedOnboarding"/> under <see cref="LockDomain.Settings"/>,
    /// preserving concurrent edits such as window placement and baseline dismissals.
    /// </summary>
    /// <param name="completed">Whether cold-start onboarding has finished.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> SetOnboardingCompletedAsync(
        bool completed,
        CancellationToken cancellationToken = default)
    {
        return MutateSettingsUnderLockAsync(
            "settings.set-onboarding-completed",
            current => current with { HasCompletedOnboarding = completed },
            recordSnapshot: false,
            sourceSummary: null,
            cancellationToken);
    }

    /// <summary>
    /// Atomically updates <see cref="WinRackSettings.UnifiedProxy"/> under <see cref="LockDomain.Settings"/>,
    /// preserving all unrelated user preferences while recording a <see cref="IChangeJournal"/> rollback snapshot.
    /// </summary>
    /// <param name="unifiedProxy">Unified proxy settings record to persist, or <see langword="null"/> to reset to system default.</param>
    /// <param name="sourceSummary">Optional secret-redacted snapshot source summary description.</param>
    /// <param name="trigger">Change journal trigger recorded for the snapshot; defaults to <see cref="ChangeTrigger.UnifiedProxySync"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated normalized settings document or structured failure.</returns>
    public ValueTask<WinRackResult<WinRackSettings>> UpdateUnifiedProxyAsync(
        UnifiedProxySettingsRecord? unifiedProxy,
        string? sourceSummary = null,
        ChangeTrigger trigger = ChangeTrigger.UnifiedProxySync,
        CancellationToken cancellationToken = default)
    {
        return MutateSettingsUnderLockAsync(
            "settings.update-unified-proxy",
            current => current with { UnifiedProxy = unifiedProxy },
            recordSnapshot: true,
            sourceSummary: sourceSummary ?? "Update WinRack unified proxy preference",
            cancellationToken,
            trigger: trigger);
    }

    private async ValueTask<WinRackResult<WinRackSettings>> MutateSettingsUnderLockAsync(
        string lockOperation,
        Func<WinRackSettings, WinRackSettings> mutator,
        bool recordSnapshot,
        string? sourceSummary,
        CancellationToken cancellationToken,
        bool skipIfPlacementUnchanged = false,
        ChangeTrigger trigger = ChangeTrigger.Settings)
    {
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Settings,
            lockOperation,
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
            byte[]? existingBytes = null;

            if (File.Exists(settingsPath))
            {
                try
                {
                    var info = new FileInfo(settingsPath);
                    if (info.Length > MaxSettingsFileBytes)
                    {
                        return BuildOversizedSettingsFailure<WinRackSettings>(info.Length);
                    }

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

                var loadResult = ParseOrRecoverUnderHeldLock(existingBytes, settingsPath, copyOnly: true);
                if (!loadResult.TryGetSuccess(out var loaded))
                {
                    loadResult.TryGetFailure(out var loadFailure);
                    return WinRackResult.Fail<WinRackSettings>(
                        loadFailure.Code,
                        loadFailure.Detail,
                        loadFailure.Parameters);
                }

                if (loaded.RecoveredFromCorruption)
                {
                    // Corrupt payload was backed up; do not embed raw corrupt bytes into ChangeJournal snapshots.
                    existingBytes = null;
                }

                currentSettings = loaded.Settings;
            }
            else
            {
                currentSettings = WinRackSettings.CreateDefault();
            }

            var updated = NormalizeSettings(mutator(currentSettings));
            if (skipIfPlacementUnchanged &&
                existingBytes is not null &&
                Equals(currentSettings.WindowPlacement, updated.WindowPlacement))
            {
                return WinRackResult.Ok(currentSettings);
            }

            var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(updated, IndentedJsonContext.WinRackSettings);
            if (serializedBytes.Length > MaxSettingsFileBytes)
            {
                return BuildOversizedSettingsFailure<WinRackSettings>(serializedBytes.Length);
            }

            try
            {
                if (recordSnapshot && _changeJournal is not null)
                {
                    var snapshotResult = await RecordSettingsSnapshotAsync(
                        settingsPath,
                        existingBytes,
                        serializedBytes,
                        sourceSummary ?? "Update WinRack settings",
                        trigger,
                        cancellationToken).ConfigureAwait(false);
                    if (snapshotResult.IsFailure)
                    {
                        snapshotResult.TryGetFailure(out var snapshotFailure);
                        return WinRackResult.Fail<WinRackSettings>(
                            snapshotFailure.Code,
                            snapshotFailure.Detail,
                            snapshotFailure.Parameters);
                    }
                }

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
        ChangeTrigger trigger,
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
            trigger,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private WinRackResult<SettingsLoadResult> ParseOrRecoverUnderHeldLock(
        byte[] utf8Bytes,
        string settingsPath,
        bool copyOnly = false)
    {
        var parsed = TryParseSettingsBytes(utf8Bytes);
        return parsed.Status == SettingsParseStatus.Corrupt
            ? RecoverCorruptFileUnderLock(settingsPath, parsed.Reason!, copyOnly)
            : parsed.Result ?? WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, parsed.Reason ?? "Invalid settings.");
    }

    private WinRackResult<SettingsLoadResult> RecoverCorruptWithLockSync(string settingsPath, string initialReason)
    {
        if (_lockManager.ProcessRole == Diagnostics.ProcessRole.Uac)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, initialReason);
        }

        var lockResult = Task.Run(async () =>
                await _lockManager.AcquireAsync(LockDomain.Settings, "settings.recover-sync").ConfigureAwait(false))
            .GetAwaiter()
            .GetResult();
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<SettingsLoadResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        using (lease)
        {
            return RevalidateAndRecoverUnderLockSync(settingsPath, initialReason);
        }
    }

    private async ValueTask<WinRackResult<SettingsLoadResult>> RecoverCorruptWithLockAsync(
        string settingsPath,
        string initialReason,
        CancellationToken cancellationToken)
    {
        if (_lockManager.ProcessRole == Diagnostics.ProcessRole.Uac)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, initialReason);
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Settings,
            "settings.recover",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<SettingsLoadResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            return RevalidateAndRecoverUnderLockSync(settingsPath, initialReason);
        }
    }

    private WinRackResult<SettingsLoadResult> RevalidateAndRecoverUnderLockSync(string settingsPath, string initialReason)
    {
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok(new SettingsLoadResult(WinRackSettings.CreateDefault()));
        }

        try
        {
            var info = new FileInfo(settingsPath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return BuildOversizedSettingsFailure<SettingsLoadResult>(info.Length);
            }

            var currentBytes = AtomicFileWriter.ReadAllBytesShared(settingsPath);
            var recheck = TryParseSettingsBytes(currentBytes);
            return recheck.Status == SettingsParseStatus.Corrupt
                ? RecoverCorruptFileUnderLock(settingsPath, recheck.Reason ?? initialReason)
                : recheck.Result ?? WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.ConfigCorrupted, recheck.Reason ?? initialReason);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SettingsLoadResult>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static SettingsParseOutcome TryParseSettingsBytes(byte[] utf8Bytes)
    {
        if (utf8Bytes.Length == 0)
        {
            return new SettingsParseOutcome(SettingsParseStatus.Corrupt, null, "Settings file was empty.");
        }

        try
        {
            var versionStatus = InspectSchemaVersion(utf8Bytes, out var detectedVersion);
            if (versionStatus == SchemaInspectionStatus.TooNew)
            {
                return new SettingsParseOutcome(
                    SettingsParseStatus.Completed,
                    BuildUnsupportedSchemaFailure<SettingsLoadResult>(detectedVersion),
                    null);
            }

            if (versionStatus == SchemaInspectionStatus.Invalid)
            {
                return new SettingsParseOutcome(
                    SettingsParseStatus.Corrupt,
                    null,
                    "Settings file contains an invalid JSON object or schemaVersion.");
            }

            var parsed = JsonSerializer.Deserialize(utf8Bytes, FoundationJsonContext.Default.WinRackSettings);
            if (parsed is null || parsed.SchemaVersion <= 0)
            {
                return new SettingsParseOutcome(
                    SettingsParseStatus.Corrupt,
                    null,
                    "Settings file deserialized to null or non-positive schemaVersion.");
            }

            if (parsed.SchemaVersion > WinRackSettings.CurrentSchemaVersion)
            {
                return new SettingsParseOutcome(
                    SettingsParseStatus.Completed,
                    BuildUnsupportedSchemaFailure<SettingsLoadResult>(parsed.SchemaVersion),
                    null);
            }

            return new SettingsParseOutcome(
                SettingsParseStatus.Completed,
                WinRackResult.Ok(new SettingsLoadResult(NormalizeSettings(parsed))),
                null);
        }
        catch (JsonException)
        {
            return new SettingsParseOutcome(SettingsParseStatus.Corrupt, null, "Settings file contained malformed JSON.");
        }
    }

    internal static WinRackResult EnsureSupportedSchemaOnDisk(string settingsPath)
    {
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok();
        }

        try
        {
            var info = new FileInfo(settingsPath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return BuildOversizedSettingsFailure(info.Length);
            }

            var bytes = AtomicFileWriter.ReadAllBytesShared(settingsPath);
            return InspectSchemaVersion(bytes, out var version) == SchemaInspectionStatus.TooNew
                ? BuildUnsupportedSchemaFailure(version)
                : WinRackResult.Ok();
        }
        catch (JsonException)
        {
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

    private static WinRackResult PrepareExistingDiskForSaveUnderLock(
        string settingsPath,
        out byte[]? existingBytes,
        out string? pendingCorruptReason)
    {
        existingBytes = null;
        pendingCorruptReason = null;
        if (!File.Exists(settingsPath))
        {
            return WinRackResult.Ok();
        }

        try
        {
            var info = new FileInfo(settingsPath);
            if (info.Length > MaxSettingsFileBytes)
            {
                return BuildOversizedSettingsFailure(info.Length);
            }

            existingBytes = AtomicFileWriter.ReadAllBytesShared(settingsPath);
            var parseOutcome = TryParseSettingsBytes(existingBytes);
            if (parseOutcome.Status == SettingsParseStatus.Corrupt)
            {
                pendingCorruptReason = parseOutcome.Reason;
                existingBytes = null;
                return WinRackResult.Ok();
            }

            if (parseOutcome.Result is { } loaded && loaded.TryGetFailure(out var failure))
            {
                return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
            }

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

    private WinRackResult<SettingsLoadResult> RecoverCorruptFileUnderLock(
        string settingsPath,
        string reason,
        bool copyOnly = false)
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

            if (copyOnly)
            {
                File.Copy(settingsPath, backupPath, overwrite: false);
            }
            else
            {
                File.Move(settingsPath, backupPath, overwrite: false);
            }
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

    private static WinRackResult BuildOversizedSettingsFailure(long byteCount)
        => WinRackResult.Fail(
            WinRackErrorCode.ValidationFailed,
            $"Settings file size ({byteCount} bytes) exceeds the {MaxSettingsFileBytes}-byte limit.");

    private static WinRackResult<T> BuildOversizedSettingsFailure<T>(long byteCount)
    {
        var failure = BuildOversizedSettingsFailure(byteCount);
        failure.TryGetFailure(out var typedFailure);
        return WinRackResult.Fail<T>(typedFailure.Code, typedFailure.Detail, typedFailure.Parameters);
    }

    private sealed record SettingsParseOutcome(
        SettingsParseStatus Status,
        WinRackResult<SettingsLoadResult>? Result,
        string? Reason);

    private enum SettingsParseStatus
    {
        Completed = 0,
        Corrupt = 1,
    }

    private enum SchemaInspectionStatus
    {
        Supported = 0,
        Invalid = 1,
        TooNew = 2,
    }
}
