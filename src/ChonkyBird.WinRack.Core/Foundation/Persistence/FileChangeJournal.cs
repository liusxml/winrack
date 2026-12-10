using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// File-backed implementation of <see cref="IChangeJournal"/> storing rollback snapshots under
/// <see cref="IWinRackPathProvider.SnapshotsDirectory"/> with 30-item FIFO retention and SHA-256 drift detection.
/// </summary>
public sealed partial class FileChangeJournal : IChangeJournal
{
    private const int MaxSnapshotFileBytes = 8 * 1024 * 1024;
    private const string TimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation = unchecked((int)0x80070021);
    private static readonly string ReservedPostChangeHashPlaceholder = new('0', 64);
    private static readonly TimeSpan ReservationTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions IndentedOptions =
        new(FoundationJsonContext.Default.Options) { WriteIndented = true };

    private static readonly FoundationJsonContext IndentedJsonContext = new(IndentedOptions);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DirectoryGates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly string _normalizedSnapshotsDir;
    private readonly string _normalizedSettingsPath;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly TimeProvider _timeProvider;
    private readonly IHklmRegistryRollbackHandler? _hklmRollbackHandler;
    private readonly ICrossProcessLockManager? _lockManager;

    /// <summary>
    /// Maximum number of snapshot files retained in <c>snapshots/</c> before oldest entries are pruned.
    /// </summary>
    public const int MaxSnapshotCount = 30;

    /// <summary>
    /// Initializes a new instance of <see cref="FileChangeJournal"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider resolving <c>snapshots/</c>.</param>
    /// <param name="atomicFileWriter">Optional custom atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="hklmRollbackHandler">
    /// Optional elevated UAC handler for allowlisted <c>HKLM</c> rollback entries.
    /// When omitted, allowlisted <c>HKLM</c> rollbacks return <see cref="WinRackErrorCode.RequiresInteractiveGui"/>.
    /// </param>
    /// <param name="lockManager">
    /// Optional cross-process lock manager used to synchronize conflict checks and restores that target <c>settings.json</c>.
    /// </param>
    public FileChangeJournal(
        IWinRackPathProvider pathProvider,
        AtomicFileWriter? atomicFileWriter = null,
        TimeProvider? timeProvider = null,
        IHklmRegistryRollbackHandler? hklmRollbackHandler = null,
        ICrossProcessLockManager? lockManager = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        _pathProvider = pathProvider;
        _normalizedSnapshotsDir = Path.GetFullPath(pathProvider.SnapshotsDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _normalizedSettingsPath = Path.GetFullPath(pathProvider.SettingsFilePath);
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hklmRollbackHandler = hklmRollbackHandler;
        _lockManager = lockManager;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ChangeSnapshot>> RecordSnapshotAsync(
        ChangeTrigger trigger,
        string sourceSummary,
        IReadOnlyList<ChangeSnapshotEntry> entries,
        string? snapshotId = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(trigger))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Unknown change snapshot trigger.");
        }

        if (string.IsNullOrWhiteSpace(sourceSummary))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Snapshot source summary cannot be empty.");
        }

        if (entries is null || entries.Count == 0)
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "A snapshot must contain at least one target entry.");
        }

        var effectiveId = snapshotId ?? Guid.NewGuid().ToString("N")[..12];
        if (!SnapshotIdRegex().IsMatch(effectiveId))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Snapshot identifier must contain 1-64 ASCII alphanumeric, '-', or '_' characters.");
        }

        var entryValidation = ValidateEntries(entries, requireHklmHandler: false);
        if (entryValidation.TryGetFailure(out var validationFailure))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                validationFailure.Code,
                validationFailure.Detail,
                validationFailure.Parameters);
        }

        var ensureResult = _pathProvider.EnsureDirectoriesExist();
        if (ensureResult.TryGetFailure(out var ensureFailure))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                ensureFailure.Code,
                ensureFailure.Detail,
                ensureFailure.Parameters);
        }

        var gate = DirectoryGates.GetOrAdd(_normalizedSnapshotsDir, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var reservationLock = await TryAcquireJournalReservationLockAsync(
                _pathProvider.SnapshotsDirectory,
                cancellationToken).ConfigureAwait(false);
            if (reservationLock is null)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.LockBusy,
                    "Snapshot journal reservation lock timed out.");
            }

            if (FindSnapshotFilePath(effectiveId) is not null)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"A snapshot with identifier '{effectiveId}' already exists.");
            }

            var createdAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            var snapshot = new ChangeSnapshot(
                ChangeSnapshot.CurrentSchemaVersion,
                effectiveId,
                createdAtUtc,
                trigger,
                sourceSummary,
                entries.ToArray());

            var fileName = $"{createdAtUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture)}-{effectiveId}.json";
            var filePath = Path.Combine(_pathProvider.SnapshotsDirectory, fileName);
            var sizingSnapshot = BuildSizingSnapshot(snapshot);
            if (sizingSnapshot is not null)
            {
                var sizingBytes = JsonSerializer.SerializeToUtf8Bytes(sizingSnapshot, IndentedJsonContext.ChangeSnapshot);
                if (sizingBytes.Length > MaxSnapshotFileBytes)
                {
                    return WinRackResult.Fail<ChangeSnapshot>(
                        WinRackErrorCode.ValidationFailed,
                        $"Snapshot '{effectiveId}' serialized size ({sizingBytes.Length} bytes including reserved post-change hashes) exceeds the {MaxSnapshotFileBytes}-byte limit.");
                }
            }

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, IndentedJsonContext.ChangeSnapshot);
            if (jsonBytes.Length > MaxSnapshotFileBytes)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Snapshot '{effectiveId}' serialized size ({jsonBytes.Length} bytes) exceeds the {MaxSnapshotFileBytes}-byte limit.");
            }

            await _atomicFileWriter.WriteAllBytesAsync(filePath, jsonBytes, cancellationToken).ConfigureAwait(false);
            PruneSnapshotsToLimit(_pathProvider.SnapshotsDirectory);

            return WinRackResult.Ok(snapshot);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ChangeSnapshot>> FinalizePostChangeStateAsync(
        string snapshotId,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidSnapshotId(snapshotId))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Snapshot identifier is invalid.");
        }

        var gate = DirectoryGates.GetOrAdd(_normalizedSnapshotsDir, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var filePath = FindSnapshotFilePath(snapshotId);
            if (filePath is null)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Snapshot '{snapshotId}' was not found.");
            }

            await using var reservationLock = await TryAcquireJournalReservationLockAsync(
                _pathProvider.SnapshotsDirectory,
                cancellationToken).ConfigureAwait(false);
            if (reservationLock is null)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.LockBusy,
                    "Snapshot journal reservation lock timed out.");
            }

            var loaded = await ReadSnapshotFileAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (!loaded.TryGetSuccess(out var snapshot))
            {
                loaded.TryGetFailure(out var loadFailure);
                return WinRackResult.Fail<ChangeSnapshot>(
                    loadFailure.Code,
                    loadFailure.Detail,
                    loadFailure.Parameters);
            }

            var updatedEntries = new ChangeSnapshotEntry[snapshot.Entries.Count];
            for (var i = 0; i < snapshot.Entries.Count; i++)
            {
                var entry = snapshot.Entries[i];
                var currentState = ReadCurrentTargetHash(entry);
                if (currentState.TryGetFailure(out var readFailure))
                {
                    return WinRackResult.Fail<ChangeSnapshot>(
                        readFailure.Code,
                        readFailure.Detail,
                        readFailure.Parameters);
                }

                currentState.TryGetSuccess(out var actualHash);
                updatedEntries[i] = entry with { PostChangeHash = actualHash ?? string.Empty };
            }

            var updatedSnapshot = snapshot with { Entries = updatedEntries };
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(updatedSnapshot, IndentedJsonContext.ChangeSnapshot);
            if (jsonBytes.Length > MaxSnapshotFileBytes)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ValidationFailed,
                    $"Snapshot '{snapshotId}' serialized size ({jsonBytes.Length} bytes) exceeds the {MaxSnapshotFileBytes}-byte limit.");
            }

            await _atomicFileWriter.WriteAllBytesAsync(filePath, jsonBytes, cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(updatedSnapshot);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<ChangeSnapshot>>> ListSnapshotsAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshotsDir = _pathProvider.SnapshotsDirectory;
        if (!Directory.Exists(snapshotsDir))
        {
            return WinRackResult.Ok<IReadOnlyList<ChangeSnapshot>>([]);
        }

        var orderedFiles = GetOrderedSnapshotFiles(snapshotsDir);
        var snapshots = new List<ChangeSnapshot>(orderedFiles.Count);

        foreach (var filePath in orderedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var readResult = await ReadSnapshotFileAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (readResult.TryGetSuccess(out var snapshot))
            {
                snapshots.Add(snapshot);
            }
        }

        snapshots.Sort(static (left, right) =>
        {
            var timestampComparison = right.CreatedAtUtc.CompareTo(left.CreatedAtUtc);
            return timestampComparison != 0
                ? timestampComparison
                : string.Compare(right.SnapshotId, left.SnapshotId, StringComparison.Ordinal);
        });

        return WinRackResult.Ok<IReadOnlyList<ChangeSnapshot>>(snapshots);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ChangeSnapshot>> GetSnapshotAsync(
        string snapshotId,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidSnapshotId(snapshotId))
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                "Snapshot identifier is invalid.");
        }

        var filePath = FindSnapshotFilePath(snapshotId);
        if (filePath is null)
        {
            return WinRackResult.Fail<ChangeSnapshot>(
                WinRackErrorCode.ValidationFailed,
                $"Snapshot '{snapshotId}' was not found.");
        }

        return await ReadSnapshotFileAsync(filePath, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<RollbackConflict>>> CheckRollbackConflictsAsync(
        string snapshotId,
        CancellationToken cancellationToken = default)
    {
        var lockPrep = await AcquireLockedSnapshotAsync(
            snapshotId,
            "journal.check-conflicts",
            requireHklmHandler: false,
            cancellationToken).ConfigureAwait(false);
        if (!lockPrep.TryGetSuccess(out var state))
        {
            lockPrep.TryGetFailure(out var failure);
            return WinRackResult.Fail<IReadOnlyList<RollbackConflict>>(
                failure.Code,
                failure.Detail,
                failure.Parameters);
        }

        await using (state.Lease.ConfigureAwait(false))
        {
            return DetectConflicts(state.Snapshot, ignoreAlreadyAtPreChange: false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> RollbackAsync(
        string snapshotId,
        bool forceOnConflict = false,
        CancellationToken cancellationToken = default)
    {
        var lockPrep = await AcquireLockedSnapshotAsync(
            snapshotId,
            "journal.rollback",
            requireHklmHandler: _hklmRollbackHandler is null,
            cancellationToken).ConfigureAwait(false);
        if (!lockPrep.TryGetSuccess(out var state))
        {
            lockPrep.TryGetFailure(out var failure);
            return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
        }

        var shouldBroadcastEnvironment = false;
        try
        {
            await using (state.Lease.ConfigureAwait(false))
            {
                var snapshot = state.Snapshot;
                if (SnapshotTargetsSettings(snapshot.Entries))
                {
                    var schemaGuard = WinRackSettingsStore.EnsureSupportedSchemaOnDisk(_normalizedSettingsPath);
                    if (schemaGuard.IsFailure)
                    {
                        return schemaGuard;
                    }
                }

                HashSet<int>? alreadyAtPreChangeIndices = null;
                if (!forceOnConflict)
                {
                    alreadyAtPreChangeIndices = [];
                    var conflictCheck = DetectConflicts(snapshot, ignoreAlreadyAtPreChange: true, alreadyAtPreChangeIndices);
                    if (!conflictCheck.TryGetSuccess(out var conflicts))
                    {
                        conflictCheck.TryGetFailure(out var conflictReadFailure);
                        return WinRackResult.Fail(
                            conflictReadFailure.Code,
                            conflictReadFailure.Detail,
                            conflictReadFailure.Parameters);
                    }

                    if (conflicts.Count > 0)
                    {
                        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["snapshotId"] = snapshot.SnapshotId,
                            ["conflictCount"] = conflicts.Count.ToString(CultureInfo.InvariantCulture),
                            ["firstConflictTarget"] = conflicts[0].TargetDisplay,
                        };

                        return WinRackResult.Fail(
                            WinRackErrorCode.SnapshotConflict,
                            $"Detected {conflicts.Count} external modification conflict(s) since snapshot '{snapshot.SnapshotId}'.",
                            metadata);
                    }
                }

                for (var i = snapshot.Entries.Count - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (alreadyAtPreChangeIndices is not null && alreadyAtPreChangeIndices.Contains(i))
                    {
                        continue;
                    }

                    var entry = snapshot.Entries[i];
                    var applyResult = await ApplyRollbackEntryAsync(snapshot.Trigger, entry, cancellationToken)
                        .ConfigureAwait(false);
                    if (applyResult.TryGetFailure(out var applyFailure))
                    {
                        return WinRackResult.Fail(applyFailure.Code, applyFailure.Detail, applyFailure.Parameters);
                    }

                    if (applyResult.TryGetSuccess(out var envMutated) && envMutated)
                    {
                        shouldBroadcastEnvironment = true;
                    }
                }
            }

            return WinRackResult.Ok();
        }
        finally
        {
            if (shouldBroadcastEnvironment)
            {
                _ = Win32EnvironmentInterop.BroadcastEnvironmentChange();
            }
        }
    }

    /// <summary>
    /// Computes lowercase hexadecimal SHA-256 digest of the provided bytes.
    /// </summary>
    /// <param name="data">Bytes to hash.</param>
    /// <returns>Lowercase 64-character hex string.</returns>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
        => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>
    /// Computes lowercase hexadecimal SHA-256 digest of UTF-8 text.
    /// </summary>
    /// <param name="text">Text to encode as UTF-8 and hash.</param>
    /// <returns>Lowercase 64-character hex string.</returns>
    public static string ComputeSha256Hex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// Computes the canonical SHA-256 digest representing a typed registry value.
    /// </summary>
    /// <param name="kind">Registry value kind.</param>
    /// <param name="serializedValue">Canonical serialized string representation of the registry value.</param>
    /// <returns>Lowercase 64-character hex string.</returns>
    public static string ComputeRegistryValueHash(RegistryValueKind kind, string serializedValue)
    {
        ArgumentNullException.ThrowIfNull(serializedValue);
        return ComputeSha256Hex($"{kind}:{serializedValue}");
    }

    /// <summary>
    /// Determines whether an <c>HKLM</c> subkey and value pair is explicitly allowlisted for WinRack Checkup changes.
    /// </summary>
    /// <param name="subKey">Subkey path relative to <c>HKEY_LOCAL_MACHINE</c>.</param>
    /// <param name="valueName">Registry value name.</param>
    /// <returns><see langword="true"/> if allowlisted; otherwise, <see langword="false"/>.</returns>
    public static bool IsAllowedHklmTarget(string subKey, string valueName)
    {
        var normalizedSubKey = subKey.Replace('/', '\\').Trim('\\');
        return (string.Equals(normalizedSubKey, @"SYSTEM\CurrentControlSet\Control\FileSystem", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(valueName, "LongPathsEnabled", StringComparison.OrdinalIgnoreCase)) ||
               (string.Equals(normalizedSubKey, @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(valueName, "AllowDevelopmentWithoutDevLicense", StringComparison.OrdinalIgnoreCase));
    }

    private static WinRackResult ValidateEntries(IReadOnlyList<ChangeSnapshotEntry> entries, bool requireHklmHandler)
    {
        foreach (var entry in entries)
        {
            if (entry is null || !Enum.IsDefined(entry.TargetKind))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    "Snapshot contains an invalid target entry.");
            }

            if (IsFileTargetKind(entry.TargetKind))
            {
                if (string.IsNullOrWhiteSpace(entry.TargetPath))
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.ValidationFailed,
                        "File snapshot entries must specify a non-empty TargetPath.");
                }

                continue;
            }

            if (!TryParseRegistryPath(entry.RegistryKey, out var hive, out var subKey) ||
                IsInvalidRegistryValueName(entry.ValueName))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    $"Invalid registry target '{entry.RegistryKey}\\{entry.ValueName}'.");
            }

            if (hive == RegistryHive.LocalMachine)
            {
                if (!IsAllowedHklmTarget(subKey, entry.ValueName!))
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.ValidationFailed,
                        $"Unmanaged HKLM registry target '{subKey}\\{entry.ValueName}' is forbidden by security policy.");
                }

                if (requireHklmHandler)
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.RequiresInteractiveGui,
                        $"Rolling back HKLM registry key '{subKey}\\{entry.ValueName}' requires an elevated UAC channel.");
                }
            }

            if (entry.ExistedBefore)
            {
                if (!TryParseValueKind(entry.ValueKind, out var parsedKind))
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.ValidationFailed,
                        $"Unsupported registry value kind '{entry.ValueKind}'.");
                }

                if (hive == RegistryHive.LocalMachine &&
                    (parsedKind != RegistryValueKind.DWord ||
                     !int.TryParse(entry.PreviousContent, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hklmValue) ||
                     hklmValue is not (0 or 1)))
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.ValidationFailed,
                        $"HKLM rollback target '{subKey}\\{entry.ValueName}' requires DWord value 0 or 1.");
                }

                if (!TryDeserializeRegistryValue(parsedKind, entry.PreviousContent, out _))
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.ValidationFailed,
                        $"Previous content for registry target '{subKey}\\{entry.ValueName}' could not be parsed as {parsedKind}.");
                }
            }
        }

        return WinRackResult.Ok();
    }

    private static ChangeSnapshot? BuildSizingSnapshot(ChangeSnapshot snapshot)
    {
        if (!snapshot.Entries.Any(entry => string.IsNullOrEmpty(entry.PostChangeHash)))
        {
            return null;
        }

        var sizedEntries = new ChangeSnapshotEntry[snapshot.Entries.Count];
        for (var i = 0; i < snapshot.Entries.Count; i++)
        {
            var entry = snapshot.Entries[i];
            sizedEntries[i] = string.IsNullOrEmpty(entry.PostChangeHash)
                ? entry with { PostChangeHash = ReservedPostChangeHashPlaceholder }
                : entry;
        }

        return snapshot with { Entries = sizedEntries };
    }

    private static WinRackResult<IReadOnlyList<RollbackConflict>> DetectConflicts(
        ChangeSnapshot snapshot,
        bool ignoreAlreadyAtPreChange,
        HashSet<int>? alreadyAtPreChangeIndices = null)
    {
        var conflicts = new List<RollbackConflict>();

        for (var i = 0; i < snapshot.Entries.Count; i++)
        {
            var entry = snapshot.Entries[i];
            var currentState = ReadCurrentTargetHash(entry);
            if (currentState.TryGetFailure(out var failure))
            {
                return WinRackResult.Fail<IReadOnlyList<RollbackConflict>>(
                    failure.Code,
                    failure.Detail,
                    failure.Parameters);
            }

            currentState.TryGetSuccess(out var actualHash);
            if (ignoreAlreadyAtPreChange && IsAlreadyAtPreChangeState(entry, actualHash))
            {
                alreadyAtPreChangeIndices?.Add(i);
                continue;
            }

            var displayTarget = FormatDisplayTarget(entry);

            if (entry.PostChangeHash is "")
            {
                if (actualHash is not null)
                {
                    conflicts.Add(new RollbackConflict(
                        entry.TargetKind,
                        displayTarget,
                        ExpectedHash: string.Empty,
                        ActualHash: actualHash,
                        Reason: "Target was expected to be absent after the recorded operation, but currently exists with external content."));
                }

                continue;
            }

            if (!entry.ExistedBefore && entry.PostChangeHash is null)
            {
                if (actualHash is not null)
                {
                    conflicts.Add(new RollbackConflict(
                        entry.TargetKind,
                        displayTarget,
                        ExpectedHash: string.Empty,
                        ActualHash: actualHash,
                        Reason: "Target did not exist before the operation and has no finalized post-change hash, yet currently exists."));
                }

                continue;
            }

            var expectedHash = entry.PostChangeHash ?? ResolvePreChangeHashFallback(entry);
            if (expectedHash is null)
            {
                continue;
            }

            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                var reason = actualHash is null
                    ? "Target was modified or deleted externally after snapshot capture."
                    : "Target content hash no longer matches the state recorded by WinRack.";

                conflicts.Add(new RollbackConflict(
                    entry.TargetKind,
                    displayTarget,
                    expectedHash,
                    actualHash,
                    reason));
            }
        }

        return WinRackResult.Ok<IReadOnlyList<RollbackConflict>>(conflicts);
    }

    private async ValueTask<WinRackResult<(ChangeSnapshot Snapshot, IAsyncDisposable Lease)>> AcquireLockedSnapshotAsync(
        string snapshotId,
        string operation,
        bool requireHklmHandler,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var initialResult = await GetSnapshotAsync(snapshotId, cancellationToken).ConfigureAwait(false);
            if (!initialResult.TryGetSuccess(out var initialSnapshot))
            {
                initialResult.TryGetFailure(out var failure);
                return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                    failure.Code,
                    failure.Detail,
                    failure.Parameters);
            }

            var initialValidation = ValidateEntries(initialSnapshot.Entries, requireHklmHandler);
            if (initialValidation.TryGetFailure(out var valFailure))
            {
                return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                    valFailure.Code,
                    valFailure.Detail,
                    valFailure.Parameters);
            }

            var lockDomains = GetRollbackLockDomains(initialSnapshot.Trigger, initialSnapshot.Entries);
            var hkcuScopes = GetHkcuScopeTokens(initialSnapshot.Entries);

            ICrossProcessLockLease? domainLease = null;
            IAsyncDisposable? hkcuLease = null;

            try
            {
                if (_lockManager is not null && lockDomains.Count > 0)
                {
                    var lockResult = await _lockManager.AcquireManyAsync(
                        lockDomains,
                        operation,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!lockResult.TryGetSuccess(out domainLease))
                    {
                        lockResult.TryGetFailure(out var lockFailure);
                        return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                            lockFailure.Code,
                            lockFailure.Detail,
                            lockFailure.Parameters);
                    }
                }

                if (hkcuScopes.Count > 0)
                {
                    var timeout = _lockManager?.ProcessRole == ProcessRole.Cli
                        ? TimeSpan.FromSeconds(2)
                        : TimeSpan.FromSeconds(10);
                    var hkcuResult = await HkcuRegistryLock.TryAcquireManyAsync(hkcuScopes, timeout, cancellationToken)
                        .ConfigureAwait(false);
                    if (!hkcuResult.TryGetSuccess(out hkcuLease))
                    {
                        await DisposeLeaseAsync(domainLease).ConfigureAwait(false);
                        hkcuResult.TryGetFailure(out var hkcuFailure);
                        return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                            hkcuFailure.Code,
                            hkcuFailure.Detail,
                            hkcuFailure.Parameters);
                    }
                }

                // Reload snapshot under acquired locks so unfinalized snapshots read prior to lock acquisition
                // pick up finalized post-change hashes once the owning mutator finishes.
                var reloadedResult = await GetSnapshotAsync(snapshotId, cancellationToken).ConfigureAwait(false);
                if (!reloadedResult.TryGetSuccess(out var reloadedSnapshot))
                {
                    await DisposeLeaseAsync(hkcuLease).ConfigureAwait(false);
                    await DisposeLeaseAsync(domainLease).ConfigureAwait(false);
                    reloadedResult.TryGetFailure(out var reloadFailure);
                    return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                        reloadFailure.Code,
                        reloadFailure.Detail,
                        reloadFailure.Parameters);
                }

                var reloadedValidation = ValidateEntries(reloadedSnapshot.Entries, requireHklmHandler);
                if (reloadedValidation.TryGetFailure(out var reloadValFailure))
                {
                    await DisposeLeaseAsync(hkcuLease).ConfigureAwait(false);
                    await DisposeLeaseAsync(domainLease).ConfigureAwait(false);
                    return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
                        reloadValFailure.Code,
                        reloadValFailure.Detail,
                        reloadValFailure.Parameters);
                }

                var updatedDomains = GetRollbackLockDomains(reloadedSnapshot.Trigger, reloadedSnapshot.Entries);
                var updatedScopes = GetHkcuScopeTokens(reloadedSnapshot.Entries);
                if (lockDomains.SequenceEqual(updatedDomains) &&
                    hkcuScopes.SequenceEqual(updatedScopes, StringComparer.Ordinal))
                {
                    return WinRackResult.Ok<(ChangeSnapshot, IAsyncDisposable)>(
                        (reloadedSnapshot, new CombinedLockLease(domainLease, hkcuLease)));
                }

                await DisposeLeaseAsync(hkcuLease).ConfigureAwait(false);
                await DisposeLeaseAsync(domainLease).ConfigureAwait(false);
            }
            catch
            {
                await DisposeLeaseAsync(hkcuLease).ConfigureAwait(false);
                await DisposeLeaseAsync(domainLease).ConfigureAwait(false);
                throw;
            }
        }

        return WinRackResult.Fail<(ChangeSnapshot, IAsyncDisposable)>(
            WinRackErrorCode.LockBusy,
            $"Snapshot '{snapshotId}' changed lock scope while waiting for locks.");
    }

    private static List<string> GetHkcuScopeTokens(IReadOnlyList<ChangeSnapshotEntry> entries)
    {
        var tokens = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.TargetKind == SnapshotTargetKind.RegistryValue &&
                TryParseRegistryPath(entry.RegistryKey, out var hive, out var subKey) &&
                hive == RegistryHive.CurrentUser)
            {
                var scope = HkcuRegistryLock.ResolveScopeToken(subKey);
                if (!tokens.Contains(scope, StringComparer.Ordinal))
                {
                    tokens.Add(scope);
                }
            }
        }

        tokens.Sort(StringComparer.Ordinal);
        return tokens;
    }

    private static async ValueTask DisposeLeaseAsync(IAsyncDisposable? lease)
    {
        if (lease is not null)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CombinedLockLease(IAsyncDisposable? first, IAsyncDisposable? second) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await DisposeLeaseAsync(second).ConfigureAwait(false);
            await DisposeLeaseAsync(first).ConfigureAwait(false);
        }
    }

    private List<LockDomain> GetRollbackLockDomains(
        ChangeTrigger trigger,
        IReadOnlyList<ChangeSnapshotEntry> entries)
    {
        var domains = new List<LockDomain>(3);
        if (SnapshotTargetsSettings(entries))
        {
            domains.Add(LockDomain.Settings);
        }

        if (SnapshotTargetsScoopConfig(entries))
        {
            domains.Add(LockDomain.Scoop);
        }

        if (trigger == ChangeTrigger.VfoxConfig || SnapshotTargetsVfoxConfig(entries))
        {
            domains.Add(LockDomain.Vfox);
        }

        if (trigger == ChangeTrigger.LauncherRegistry)
        {
            domains.Add(LockDomain.Launcher);
        }

        return domains;
    }

    private static bool IsFileTargetKind(SnapshotTargetKind targetKind)
        => targetKind is SnapshotTargetKind.JsonFile or SnapshotTargetKind.YamlFile or SnapshotTargetKind.TextFile;

    private bool SnapshotTargetsSettings(IReadOnlyList<ChangeSnapshotEntry> entries)
        => entries.Any(entry =>
            IsFileTargetKind(entry.TargetKind) &&
            !string.IsNullOrWhiteSpace(entry.TargetPath) &&
            string.Equals(Path.GetFullPath(entry.TargetPath), _normalizedSettingsPath, StringComparison.OrdinalIgnoreCase));

    private static bool SnapshotTargetsVfoxConfig(IReadOnlyList<ChangeSnapshotEntry> entries)
        => entries.Any(static entry =>
            entry.TargetKind == SnapshotTargetKind.YamlFile &&
            !string.IsNullOrWhiteSpace(entry.TargetPath) &&
            string.Equals(Path.GetFileName(entry.TargetPath), "config.yaml", StringComparison.OrdinalIgnoreCase));

    private bool SnapshotTargetsScoopConfig(IReadOnlyList<ChangeSnapshotEntry> entries)
        => entries.Any(entry =>
        {
            if (entry.TargetKind != SnapshotTargetKind.JsonFile || string.IsNullOrWhiteSpace(entry.TargetPath))
            {
                return false;
            }

            var fullPath = Path.GetFullPath(entry.TargetPath);
            if (string.Equals(fullPath, _normalizedSettingsPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fileName = Path.GetFileName(fullPath);
            var parentName = Path.GetFileName(Path.GetDirectoryName(fullPath));
            return string.Equals(fileName, "config.json", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(parentName, "scoop", StringComparison.OrdinalIgnoreCase);
        });

    private static bool IsAlreadyAtPreChangeState(ChangeSnapshotEntry entry, string? actualHash)
    {
        if (!entry.ExistedBefore)
        {
            return actualHash is null;
        }

        return ResolvePreChangeHashFallback(entry) is { } preHash &&
               string.Equals(actualHash, preHash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<FileStream?> TryAcquireJournalReservationLockAsync(
        string snapshotsDirectory,
        CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(snapshotsDirectory, ".journal.lock");
        var startTimestamp = Stopwatch.GetTimestamp();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException ex) when (ex.HResult == HResultSharingViolation || ex.HResult == HResultLockViolation)
            {
                if (Stopwatch.GetElapsedTime(startTimestamp) >= ReservationTimeout)
                {
                    return null;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static WinRackResult<string?> ReadCurrentTargetHash(ChangeSnapshotEntry entry)
    {
        if (IsFileTargetKind(entry.TargetKind))
        {
            var fullPath = Path.GetFullPath(entry.TargetPath!);
            if (!File.Exists(fullPath))
            {
                return WinRackResult.Ok<string?>(null);
            }

            try
            {
                var bytes = AtomicFileWriter.ReadAllBytesShared(fullPath);
                return WinRackResult.Ok<string?>(ComputeSha256Hex(bytes));
            }
            catch (IOException ex)
            {
                return WinRackResult.Fail<string?>(WinRackErrorCode.GeneralError, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return WinRackResult.Fail<string?>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }

        if (!TryParseRegistryPath(entry.RegistryKey, out var hive, out var subKey) ||
            IsInvalidRegistryValueName(entry.ValueName))
        {
            return WinRackResult.Fail<string?>(
                WinRackErrorCode.ValidationFailed,
                "Invalid registry target in snapshot entry.");
        }

        var valueName = entry.ValueName!;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            if (key is null)
            {
                return WinRackResult.Ok<string?>(null);
            }

            var value = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null)
            {
                return WinRackResult.Ok<string?>(null);
            }

            var kind = key.GetValueKind(valueName);
            var serialized = SerializeRegistryValue(kind, value);
            return WinRackResult.Ok<string?>(ComputeRegistryValueHash(kind, serialized));
        }
        catch (SecurityException ex)
        {
            return WinRackResult.Fail<string?>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<string?>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<string?>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private async ValueTask<WinRackResult<bool>> ApplyRollbackEntryAsync(
        ChangeTrigger trigger,
        ChangeSnapshotEntry entry,
        CancellationToken cancellationToken)
    {
        if (IsFileTargetKind(entry.TargetKind))
        {
            var fullPath = Path.GetFullPath(entry.TargetPath!);
            try
            {
                if (!entry.ExistedBefore)
                {
                    if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                    }

                    return WinRackResult.Ok(false);
                }

                await _atomicFileWriter.WriteAllTextAsync(
                    fullPath,
                    entry.PreviousContent ?? string.Empty,
                    cancellationToken).ConfigureAwait(false);
                return WinRackResult.Ok(false);
            }
            catch (IOException ex)
            {
                return WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }

        if (!TryParseRegistryPath(entry.RegistryKey, out var hive, out var subKey) ||
            IsInvalidRegistryValueName(entry.ValueName))
        {
            return WinRackResult.Fail<bool>(
                WinRackErrorCode.ValidationFailed,
                "Invalid registry target in snapshot entry.");
        }

        var valueName = entry.ValueName!;

        if (hive == RegistryHive.LocalMachine)
        {
            if (_hklmRollbackHandler is null)
            {
                return WinRackResult.Fail<bool>(
                    WinRackErrorCode.RequiresInteractiveGui,
                    $"Rolling back HKLM registry key '{subKey}\\{valueName}' requires an elevated UAC channel.");
            }

            var hklmResult = await _hklmRollbackHandler.ApplyHklmRollbackAsync(entry, cancellationToken)
                .ConfigureAwait(false);
            return hklmResult.TryGetFailure(out var hklmFailure)
                ? WinRackResult.Fail<bool>(hklmFailure.Code, hklmFailure.Detail, hklmFailure.Parameters)
                : WinRackResult.Ok(false);
        }

        try
        {
            var isEnvironment = string.Equals(subKey, "Environment", StringComparison.OrdinalIgnoreCase);
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            if (!entry.ExistedBefore)
            {
                var shouldPruneEmptyKey = false;
                using (var existingKey = baseKey.OpenSubKey(subKey, writable: true))
                {
                    if (existingKey is not null)
                    {
                        existingKey.DeleteValue(valueName, throwOnMissingValue: false);
                        shouldPruneEmptyKey = trigger == ChangeTrigger.LauncherRegistry &&
                            existingKey.ValueCount == 0 &&
                            existingKey.SubKeyCount == 0 &&
                            IsPrunableLauncherContextMenuSubKey(subKey);
                    }
                }

                if (shouldPruneEmptyKey)
                {
                    baseKey.DeleteSubKey(subKey, throwOnMissingSubKey: false);
                }

                return WinRackResult.Ok(isEnvironment);
            }

            if (!TryParseValueKind(entry.ValueKind, out var kind) ||
                !TryDeserializeRegistryValue(kind, entry.PreviousContent, out var deserializedValue))
            {
                return WinRackResult.Fail<bool>(
                    WinRackErrorCode.ValidationFailed,
                    $"Invalid registry rollback payload for '{subKey}\\{valueName}'.");
            }

            using (var writableKey = baseKey.CreateSubKey(subKey, writable: true))
            {
                writableKey.SetValue(valueName, deserializedValue!, kind);
            }

            return WinRackResult.Ok(isEnvironment);
        }
        catch (SecurityException ex)
        {
            return WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private string? FindSnapshotFilePath(string snapshotId)
    {
        var snapshotsDir = _pathProvider.SnapshotsDirectory;
        if (!Directory.Exists(snapshotsDir))
        {
            return null;
        }

        var expectedSuffix = $"-{snapshotId}.json";
        return Directory.EnumerateFiles(snapshotsDir, $"*{expectedSuffix}", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(candidate => HasExactSnapshotId(candidate, snapshotId));
    }

    private static bool HasExactSnapshotId(string filePath, string snapshotId)
    {
        var fileName = Path.GetFileName(filePath);
        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dashIndex = fileName.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex <= 0)
        {
            return false;
        }

        var timestampPrefix = fileName.AsSpan(0, dashIndex);
        if (!DateTimeOffset.TryParseExact(
                timestampPrefix,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out _))
        {
            return false;
        }

        var extractedId = fileName.AsSpan(dashIndex + 1, fileName.Length - dashIndex - 1 - 5);
        return MemoryExtensions.Equals(extractedId, snapshotId, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<WinRackResult<ChangeSnapshot>> ReadSnapshotFileAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSnapshotFileBytes)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"Snapshot file '{Path.GetFileName(filePath)}' is missing, empty, or exceeds size limits.");
            }

            var bytes = await AtomicFileWriter.ReadAllBytesSharedAsync(filePath, cancellationToken).ConfigureAwait(false);
            var snapshot = JsonSerializer.Deserialize(bytes, FoundationJsonContext.Default.ChangeSnapshot);
            if (snapshot is null || snapshot.Entries is null)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"Snapshot file '{Path.GetFileName(filePath)}' could not be deserialized.");
            }

            if (snapshot.SchemaVersion > ChangeSnapshot.CurrentSchemaVersion)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.UnsupportedSchemaVersion,
                    $"Snapshot '{snapshot.SnapshotId}' uses unsupported schema version {snapshot.SchemaVersion}.");
            }

            if (snapshot.SchemaVersion <= 0)
            {
                return WinRackResult.Fail<ChangeSnapshot>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"Snapshot '{snapshot.SnapshotId}' contains invalid schema version {snapshot.SchemaVersion}.");
            }

            return WinRackResult.Ok(snapshot);
        }
        catch (JsonException ex)
        {
            return WinRackResult.Fail<ChangeSnapshot>(WinRackErrorCode.ConfigCorrupted, ex.Message);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<ChangeSnapshot>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<ChangeSnapshot>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static List<string> GetOrderedSnapshotFiles(string snapshotsDirectory)
    {
        var candidates = new List<(DateTimeOffset TimestampUtc, DateTime CreationUtc, string Path)>();
        foreach (var filePath in Directory.EnumerateFiles(snapshotsDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(filePath);
            var timestampUtc = TryParseFilenameTimestamp(fileName) ?? new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);
            candidates.Add((timestampUtc, File.GetCreationTimeUtc(filePath), filePath));
        }

        candidates.Sort(static (left, right) =>
        {
            var tsCmp = right.TimestampUtc.CompareTo(left.TimestampUtc);
            if (tsCmp != 0)
            {
                return tsCmp;
            }

            var createCmp = right.CreationUtc.CompareTo(left.CreationUtc);
            return createCmp != 0
                ? createCmp
                : string.Compare(Path.GetFileName(right.Path), Path.GetFileName(left.Path), StringComparison.Ordinal);
        });

        return candidates.ConvertAll(static item => item.Path);
    }

    private static void PruneSnapshotsToLimit(string snapshotsDirectory)
    {
        if (!Directory.Exists(snapshotsDirectory))
        {
            return;
        }

        var ordered = GetOrderedSnapshotFiles(snapshotsDirectory);
        for (var i = MaxSnapshotCount; i < ordered.Count; i++)
        {
            try
            {
                File.Delete(ordered[i]);
            }
            catch (IOException)
            {
                // Best-effort pruning when another reader holds the snapshot momentarily.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort pruning when file permissions restrict deletion.
            }
        }
    }

    private static DateTimeOffset? TryParseFilenameTimestamp(string fileName)
    {
        var dashIndex = fileName.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex <= 0)
        {
            return null;
        }

        return DateTimeOffset.TryParseExact(
            fileName.AsSpan(0, dashIndex),
            TimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string? ResolvePreChangeHashFallback(ChangeSnapshotEntry entry)
    {
        if (!entry.ExistedBefore)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(entry.PreviousHash))
        {
            return entry.PreviousHash;
        }

        if (IsFileTargetKind(entry.TargetKind) &&
            entry.PreviousContent is not null)
        {
            return ComputeSha256Hex(entry.PreviousContent);
        }

        return null;
    }

    private static string FormatDisplayTarget(ChangeSnapshotEntry entry)
    {
        if (IsFileTargetKind(entry.TargetKind))
        {
            return entry.TargetPath ?? string.Empty;
        }

        var displayValueName = string.IsNullOrEmpty(entry.ValueName) ? "(Default)" : entry.ValueName;
        return $"{entry.RegistryKey}\\{displayValueName}";
    }

    private static bool IsInvalidRegistryValueName(string? valueName)
        => valueName is null || (valueName.Length > 0 && string.IsNullOrWhiteSpace(valueName));

    private static bool IsPrunableLauncherContextMenuSubKey(string subKey)
    {
        var normalized = subKey.Replace('/', '\\').Trim('\\');
        return normalized.EndsWith(@"\AddToWinRack", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(@"\AddToWinRack\command", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseRegistryPath(string? registryKey, out RegistryHive hive, out string subKey)
    {
        hive = default;
        subKey = string.Empty;

        if (string.IsNullOrWhiteSpace(registryKey))
        {
            return false;
        }

        var normalized = registryKey.Replace('/', '\\').Trim();
        var sepIndex = normalized.IndexOf('\\', StringComparison.Ordinal);
        if (sepIndex <= 0 || sepIndex == normalized.Length - 1)
        {
            return false;
        }

        var root = normalized[..sepIndex];
        subKey = normalized[(sepIndex + 1)..].Trim('\\');
        if (string.IsNullOrWhiteSpace(subKey))
        {
            return false;
        }

        if (string.Equals(root, "HKCU", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(root, "HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.CurrentUser;
            return true;
        }

        if (string.Equals(root, "HKLM", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(root, "HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.LocalMachine;
            return true;
        }

        return false;
    }

    private static bool TryParseValueKind(string? rawKind, out RegistryValueKind kind)
    {
        kind = RegistryValueKind.None;
        if (string.IsNullOrWhiteSpace(rawKind) || !Enum.TryParse(rawKind, ignoreCase: true, out kind))
        {
            return false;
        }

        return kind is RegistryValueKind.String
            or RegistryValueKind.ExpandString
            or RegistryValueKind.DWord
            or RegistryValueKind.QWord
            or RegistryValueKind.MultiString
            or RegistryValueKind.Binary;
    }

    private static string SerializeRegistryValue(RegistryValueKind kind, object value) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => value.ToString() ?? string.Empty,
        RegistryValueKind.DWord => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.ToBase64String((byte[])value),
        RegistryValueKind.MultiString => SerializeMultiString((string[])value),
        _ => value.ToString() ?? string.Empty,
    };

    private static string SerializeMultiString(string[] values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var item in values)
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool TryDeserializeRegistryValue(RegistryValueKind kind, string? content, out object? value)
    {
        value = null;
        if (content is null)
        {
            if (kind is RegistryValueKind.String or RegistryValueKind.ExpandString)
            {
                value = string.Empty;
                return true;
            }

            return false;
        }

        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                value = content;
                return true;

            case RegistryValueKind.DWord:
                if (long.TryParse(content, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dword) &&
                    dword is >= int.MinValue and <= uint.MaxValue)
                {
                    value = unchecked((int)dword);
                    return true;
                }

                return false;

            case RegistryValueKind.QWord:
                if (long.TryParse(content, NumberStyles.Integer, CultureInfo.InvariantCulture, out var qword))
                {
                    value = qword;
                    return true;
                }

                return false;

            case RegistryValueKind.Binary:
                try
                {
                    value = Convert.FromBase64String(content);
                    return true;
                }
                catch (FormatException)
                {
                    return false;
                }

            case RegistryValueKind.MultiString:
                try
                {
                    using var doc = JsonDocument.Parse(content);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        return false;
                    }

                    var list = new List<string>(doc.RootElement.GetArrayLength());
                    foreach (var element in doc.RootElement.EnumerateArray())
                    {
                        if (element.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }

                        list.Add(element.GetString() ?? string.Empty);
                    }

                    value = list.ToArray();
                    return true;
                }
                catch (JsonException)
                {
                    return false;
                }

            default:
                return false;
        }
    }

    private static bool IsValidSnapshotId(string? snapshotId)
        => !string.IsNullOrEmpty(snapshotId) && SnapshotIdRegex().IsMatch(snapshotId);

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotIdRegex();
}
