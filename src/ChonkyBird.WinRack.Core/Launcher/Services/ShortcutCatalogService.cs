using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;

namespace ChonkyBird.WinRack.Core.Launcher.Services;

/// <summary>
/// Thread- and cross-process-safe manifest store managing <c>shortcuts.json</c> and synchronized <c>.lnk</c>/<c>.url</c>
/// entries inside <see cref="IWinRackPathProvider.RunDirectory"/>.
/// </summary>
public sealed class ShortcutCatalogService : IShortcutCatalogService
{
    private const int MaxShortcutsFileBytes = 4 * 1024 * 1024;
    private const string TimestampFormat = "yyyyMMdd'T'HHmmssfff'Z'";
    private const string CorruptBackupGlob = "shortcuts.corrupt-*.bak";

    private static readonly JsonSerializerOptions IndentedOptions =
        new(LauncherJsonContext.Default.Options) { WriteIndented = true };

    private static readonly LauncherJsonContext IndentedJsonContext = new(IndentedOptions);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly NativeShortcutFileService _shortcutFileService;
    private readonly AliasCollisionDetector _collisionDetector;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="ShortcutCatalogService"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider resolving <c>shortcuts.json</c> and <c>run/</c>.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Launcher"/>.</param>
    /// <param name="shortcutFileService">Native <c>.lnk</c>/<c>.url</c> file service.</param>
    /// <param name="collisionDetector">Alias syntax, reserved word, and <c>PATH</c> collision validator.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="auditLogWriter">Optional audit writer for shortcut catalog mutations.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public ShortcutCatalogService(
        IWinRackPathProvider pathProvider,
        ICrossProcessLockManager lockManager,
        NativeShortcutFileService shortcutFileService,
        AliasCollisionDetector collisionDetector,
        AtomicFileWriter? atomicFileWriter = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentNullException.ThrowIfNull(shortcutFileService);
        ArgumentNullException.ThrowIfNull(collisionDetector);

        _pathProvider = pathProvider;
        _lockManager = lockManager;
        _shortcutFileService = shortcutFileService;
        _collisionDetector = collisionDetector;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutCatalogLoadResult>> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        var shortcutsPath = _pathProvider.ShortcutsFilePath;
        if (!File.Exists(shortcutsPath))
        {
            var existingBackup = FindLatestCorruptBackupPath();
            return existingBackup is not null
                ? WinRackResult.Ok(new ShortcutCatalogLoadResult(
                    ShortcutsDocument.CreateEmpty(),
                    IsReadOnlyDegraded: true,
                    CorruptBackupPath: existingBackup,
                    DiagnosticDetail: "Catalog is in read-only recovery mode after previous corruption backup."))
                : WinRackResult.Ok(new ShortcutCatalogLoadResult(ShortcutsDocument.CreateEmpty()));
        }

        var readOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken).ConfigureAwait(false);
        if (readOutcome.Status == CatalogParseStatus.Valid)
        {
            return WinRackResult.Ok(new ShortcutCatalogLoadResult(readOutcome.Document!));
        }

        if (readOutcome.Status == CatalogParseStatus.UnsupportedSchema)
        {
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                WinRackErrorCode.UnsupportedSchemaVersion,
                readOutcome.Reason!);
        }

        if (readOutcome.Status == CatalogParseStatus.IoError)
        {
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                WinRackErrorCode.GeneralError,
                readOutcome.Reason!);
        }

        return await RecoverCorruptWithLockAsync(shortcutsPath, readOutcome.Reason!, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutEntry>> AddAsync(
        ShortcutUpsertRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.add",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutEntry>(lockFailure.Code, lockFailure.Detail, lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var docResult = await LoadCatalogForMutationUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!docResult.TryGetSuccess(out var document))
            {
                docResult.TryGetFailure(out var docFailure);
                return WinRackResult.Fail<ShortcutEntry>(docFailure.Code, docFailure.Detail, docFailure.Parameters);
            }

            var preparedResult = PrepareValidatedEntry(
                request,
                existingEntries: document.Items,
                existingEntry: null,
                createdAtUtc: _timeProvider.GetUtcNow().ToUniversalTime());
            if (!preparedResult.TryGetSuccess(out var newEntry))
            {
                preparedResult.TryGetFailure(out var prepFailure);
                return WinRackResult.Fail<ShortcutEntry>(prepFailure.Code, prepFailure.Detail, prepFailure.Parameters);
            }

            var shortcutFilePath = GetShortcutFilePath(newEntry.Alias, newEntry.Kind);
            var ensureResult = _pathProvider.EnsureDirectoriesExist();
            if (ensureResult.TryGetFailure(out var dirFailure))
            {
                return WinRackResult.Fail<ShortcutEntry>(dirFailure.Code, dirFailure.Detail, dirFailure.Parameters);
            }

            var fileResult = _shortcutFileService.CreateOrUpdateShortcut(
                shortcutFilePath,
                newEntry.Kind,
                newEntry.TargetPath,
                newEntry.Arguments,
                newEntry.WorkingDirectory,
                newEntry.IconPath);
            if (fileResult.TryGetFailure(out var fileFailure))
            {
                return WinRackResult.Fail<ShortcutEntry>(fileFailure.Code, fileFailure.Detail, fileFailure.Parameters);
            }

            var updatedDoc = document with { Items = [.. document.Items, newEntry] };
            var saveResult = await SaveDocumentUnlockedAsync(updatedDoc, cancellationToken).ConfigureAwait(false);
            if (saveResult.TryGetFailure(out var saveFailure))
            {
                TryDeleteFileSilent(shortcutFilePath);
                return WinRackResult.Fail<ShortcutEntry>(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.add",
                newEntry.Alias,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                newEntry.TargetPath,
                cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(newEntry);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutEntry>> UpdateAsync(
        string aliasId,
        ShortcutUpsertRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(aliasId))
        {
            return WinRackResult.Fail<ShortcutEntry>(WinRackErrorCode.ValidationFailed, "AliasId cannot be empty.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.update",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutEntry>(lockFailure.Code, lockFailure.Detail, lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var docResult = await LoadCatalogForMutationUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!docResult.TryGetSuccess(out var document))
            {
                docResult.TryGetFailure(out var docFailure);
                return WinRackResult.Fail<ShortcutEntry>(docFailure.Code, docFailure.Detail, docFailure.Parameters);
            }

            var index = FindEntryIndex(document.Items, aliasId);
            if (index < 0)
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.ValidationFailed,
                    $"Shortcut entry '{aliasId}' was not found.");
            }

            var existingEntry = document.Items[index];
            var preparedResult = PrepareValidatedEntry(
                request,
                existingEntries: document.Items,
                existingEntry: existingEntry,
                createdAtUtc: existingEntry.CreatedAtUtc);
            if (!preparedResult.TryGetSuccess(out var updatedEntry))
            {
                preparedResult.TryGetFailure(out var prepFailure);
                return WinRackResult.Fail<ShortcutEntry>(prepFailure.Code, prepFailure.Detail, prepFailure.Parameters);
            }

            var oldFilePath = GetShortcutFilePath(existingEntry.Alias, existingEntry.Kind);
            var newFilePath = GetShortcutFilePath(updatedEntry.Alias, updatedEntry.Kind);
            var sameFilePath = string.Equals(oldFilePath, newFilePath, StringComparison.OrdinalIgnoreCase);

            byte[]? priorBytes = sameFilePath && File.Exists(oldFilePath)
                ? await AtomicFileWriter.ReadAllBytesSharedAsync(oldFilePath, cancellationToken).ConfigureAwait(false)
                : null;

            var fileResult = _shortcutFileService.CreateOrUpdateShortcut(
                newFilePath,
                updatedEntry.Kind,
                updatedEntry.TargetPath,
                updatedEntry.Arguments,
                updatedEntry.WorkingDirectory,
                updatedEntry.IconPath);
            if (fileResult.TryGetFailure(out var fileFailure))
            {
                return WinRackResult.Fail<ShortcutEntry>(fileFailure.Code, fileFailure.Detail, fileFailure.Parameters);
            }

            var updatedItems = new ShortcutEntry[document.Items.Count];
            for (var i = 0; i < document.Items.Count; i++)
            {
                updatedItems[i] = i == index ? updatedEntry : document.Items[i];
            }

            var saveResult = await SaveDocumentUnlockedAsync(document with { Items = updatedItems }, cancellationToken)
                .ConfigureAwait(false);
            if (saveResult.TryGetFailure(out var saveFailure))
            {
                RestoreFileAfterFailedSave(sameFilePath, newFilePath, priorBytes);
                return WinRackResult.Fail<ShortcutEntry>(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
            }

            if (!sameFilePath)
            {
                TryDeleteFileSilent(oldFilePath);
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.update",
                updatedEntry.Alias,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                updatedEntry.TargetPath,
                cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(updatedEntry);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutEntry>> RemoveAsync(
        string aliasId,
        bool requireScoopManaged = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(aliasId))
        {
            return WinRackResult.Fail<ShortcutEntry>(WinRackErrorCode.ValidationFailed, "AliasId cannot be empty.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.remove",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutEntry>(lockFailure.Code, lockFailure.Detail, lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var docResult = await LoadCatalogForMutationUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!docResult.TryGetSuccess(out var document))
            {
                docResult.TryGetFailure(out var docFailure);
                return WinRackResult.Fail<ShortcutEntry>(docFailure.Code, docFailure.Detail, docFailure.Parameters);
            }

            var index = FindEntryIndex(document.Items, aliasId);
            if (index < 0)
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.ValidationFailed,
                    $"Shortcut entry '{aliasId}' was not found.");
            }

            var target = document.Items[index];
            if (requireScoopManaged && target.Owner != ShortcutOwner.ScoopManaged)
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.RequiresInteractiveGui,
                    $"Removing user-custom shortcut '{target.Alias}' requires the interactive desktop application.");
            }

            ShortcutEntry[] remaining = new ShortcutEntry[document.Items.Count - 1];
            var writeIdx = 0;
            for (var i = 0; i < document.Items.Count; i++)
            {
                if (i != index)
                {
                    remaining[writeIdx++] = document.Items[i];
                }
            }
            var saveResult = await SaveDocumentUnlockedAsync(document with { Items = remaining }, cancellationToken)
                .ConfigureAwait(false);
            if (saveResult.TryGetFailure(out var saveFailure))
            {
                return WinRackResult.Fail<ShortcutEntry>(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
            }

            TryDeleteFileSilent(GetShortcutFilePath(target.Alias, target.Kind));

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.remove",
                target.Alias,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(target);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<ShortcutEntry>>> RemoveByScoopAppAsync(
        string scoopAppName,
        ShortcutScoopScope? scoopScope = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scoopAppName))
        {
            return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                WinRackErrorCode.ValidationFailed,
                "Scoop app name cannot be empty.");
        }

        var normalizedAppName = scoopAppName.Trim();
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.remove-scoop-app",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var docResult = await LoadCatalogForMutationUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!docResult.TryGetSuccess(out var document))
            {
                docResult.TryGetFailure(out var docFailure);
                return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                    docFailure.Code,
                    docFailure.Detail,
                    docFailure.Parameters);
            }

            List<ShortcutEntry> removed = [];
            List<ShortcutEntry> kept = [];

            foreach (var item in document.Items)
            {
                var matches = item.Owner == ShortcutOwner.ScoopManaged &&
                              string.Equals(item.ScoopAppName, normalizedAppName, StringComparison.OrdinalIgnoreCase) &&
                              (scoopScope is null || item.ScoopScope == scoopScope);
                if (matches)
                {
                    removed.Add(item);
                }
                else
                {
                    kept.Add(item);
                }
            }

            if (removed.Count == 0)
            {
                return WinRackResult.Ok<IReadOnlyList<ShortcutEntry>>(removed);
            }

            var saveResult = await SaveDocumentUnlockedAsync(document with { Items = kept }, cancellationToken)
                .ConfigureAwait(false);
            if (saveResult.TryGetFailure(out var saveFailure))
            {
                return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                    saveFailure.Code,
                    saveFailure.Detail,
                    saveFailure.Parameters);
            }

            foreach (var entry in removed)
            {
                TryDeleteFileSilent(GetShortcutFilePath(entry.Alias, entry.Kind));
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.remove-scoop-app",
                normalizedAppName,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                $"Removed {removed.Count} shortcut(s).",
                cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok<IReadOnlyList<ShortcutEntry>>(removed);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>>> InspectHealthAsync(
        CancellationToken cancellationToken = default)
    {
        var loadResult = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loadResult.TryGetSuccess(out var state))
        {
            loadResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                failure.Code,
                failure.Detail,
                failure.Parameters);
        }

        if (state.IsReadOnlyDegraded)
        {
            return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                WinRackErrorCode.ConfigCorrupted,
                state.DiagnosticDetail ?? "Shortcuts catalog is corrupted and in read-only recovery mode.");
        }

        var diagnostics = new ShortcutDiagnosticItem[state.Document.Items.Count];
        for (var i = 0; i < state.Document.Items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            diagnostics[i] = InspectEntryHealth(state.Document.Items[i]);
        }

        return WinRackResult.Ok<IReadOnlyList<ShortcutDiagnosticItem>>(diagnostics);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutsDocument>> ResetCorruptCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.reset",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutsDocument>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var shortcutsPath = _pathProvider.ShortcutsFilePath;
            if (File.Exists(shortcutsPath))
            {
                var readOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken)
                    .ConfigureAwait(false);
                if (readOutcome.Status == CatalogParseStatus.UnsupportedSchema)
                {
                    return WinRackResult.Fail<ShortcutsDocument>(
                        WinRackErrorCode.UnsupportedSchemaVersion,
                        readOutcome.Reason!);
                }

                if (readOutcome.Status == CatalogParseStatus.Corrupt)
                {
                    BackupCorruptFileUnderLock(shortcutsPath);
                }
            }

            var emptyDoc = ShortcutsDocument.CreateEmpty();
            var saveResult = await SaveDocumentUnlockedAsync(emptyDoc, cancellationToken).ConfigureAwait(false);
            if (saveResult.TryGetFailure(out var saveFailure))
            {
                return WinRackResult.Fail<ShortcutsDocument>(
                    saveFailure.Code,
                    saveFailure.Detail,
                    saveFailure.Parameters);
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.reset",
                shortcutsPath,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(emptyDoc);
        }
    }

    internal async ValueTask<WinRackResult<ShortcutsDocument>> LoadCatalogForMutationUnlockedAsync(
        CancellationToken cancellationToken)
    {
        var shortcutsPath = _pathProvider.ShortcutsFilePath;
        if (!File.Exists(shortcutsPath))
        {
            var existingBackup = FindLatestCorruptBackupPath();
            if (existingBackup is not null)
            {
                return WinRackResult.Fail<ShortcutsDocument>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"Catalog is in read-only degraded state; review '{existingBackup}' or reset the catalog before modifying.");
            }

            return WinRackResult.Ok(ShortcutsDocument.CreateEmpty());
        }

        var readOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken).ConfigureAwait(false);
        if (readOutcome.Status == CatalogParseStatus.Valid)
        {
            return WinRackResult.Ok(readOutcome.Document!);
        }

        if (readOutcome.Status == CatalogParseStatus.UnsupportedSchema)
        {
            return WinRackResult.Fail<ShortcutsDocument>(
                WinRackErrorCode.UnsupportedSchemaVersion,
                readOutcome.Reason!);
        }

        if (readOutcome.Status == CatalogParseStatus.IoError)
        {
            return WinRackResult.Fail<ShortcutsDocument>(
                WinRackErrorCode.GeneralError,
                readOutcome.Reason!);
        }

        var backupPath = BackupCorruptFileUnderLock(shortcutsPath);
        return WinRackResult.Fail<ShortcutsDocument>(
            WinRackErrorCode.ConfigCorrupted,
            $"Corrupted shortcuts catalog was moved to '{backupPath}'. Writes are blocked until reset.");
    }

    internal async ValueTask<WinRackResult> SaveDocumentUnlockedAsync(
        ShortcutsDocument document,
        CancellationToken cancellationToken)
    {
        try
        {
            var ensureResult = _pathProvider.EnsureDirectoriesExist();
            if (ensureResult.IsFailure)
            {
                return ensureResult;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, IndentedJsonContext.ShortcutsDocument);
            if (bytes.Length > MaxShortcutsFileBytes)
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    $"Serialized shortcuts catalog ({bytes.Length} bytes) exceeds the {MaxShortcutsFileBytes}-byte limit.");
            }

            await _atomicFileWriter.WriteAllBytesAsync(_pathProvider.ShortcutsFilePath, bytes, cancellationToken)
                .ConfigureAwait(false);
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

    internal string GetShortcutFilePath(string alias, ShortcutTargetKind kind)
    {
        var ext = kind == ShortcutTargetKind.Url ? ".url" : ".lnk";
        return Path.Combine(_pathProvider.RunDirectory, $"{alias}{ext}");
    }

    internal ShortcutDiagnosticItem InspectEntryHealth(ShortcutEntry entry)
    {
        var shortcutFilePath = GetShortcutFilePath(entry.Alias, entry.Kind);

        if (!TargetExistsOnSystem(entry))
        {
            return new ShortcutDiagnosticItem(
                entry,
                ShortcutHealthStatus.TargetMissing,
                shortcutFilePath,
                Detail: $"Target '{entry.TargetPath}' does not exist or is invalid.");
        }

        if (!File.Exists(shortcutFilePath))
        {
            return new ShortcutDiagnosticItem(
                entry,
                ShortcutHealthStatus.ShortcutFileMissing,
                shortcutFilePath,
                Detail: $"Shortcut file '{shortcutFilePath}' is missing from run/.");
        }

        var readResult = NativeShortcutFileService.ReadShortcut(shortcutFilePath);
        if (!readResult.TryGetSuccess(out var metadata))
        {
            readResult.TryGetFailure(out var failure);
            return new ShortcutDiagnosticItem(
                entry,
                ShortcutHealthStatus.ShortcutFileMissing,
                shortcutFilePath,
                Detail: failure.Detail);
        }

        var expectedTarget = NormalizeComparisonTarget(entry.Kind, entry.TargetPath);
        var actualTarget = NormalizeComparisonTarget(metadata.Kind, metadata.TargetPath);
        if (!string.Equals(expectedTarget, actualTarget, StringComparison.OrdinalIgnoreCase))
        {
            return new ShortcutDiagnosticItem(
                entry,
                ShortcutHealthStatus.TargetMismatch,
                shortcutFilePath,
                ActualFileTarget: metadata.TargetPath,
                Detail: $"Shortcut file points to '{metadata.TargetPath}' instead of '{entry.TargetPath}'.");
        }

        return new ShortcutDiagnosticItem(
            entry,
            ShortcutHealthStatus.Healthy,
            shortcutFilePath,
            ActualFileTarget: metadata.TargetPath);
    }

    private WinRackResult<ShortcutEntry> PrepareValidatedEntry(
        ShortcutUpsertRequest request,
        IReadOnlyList<ShortcutEntry> existingEntries,
        ShortcutEntry? existingEntry,
        DateTimeOffset createdAtUtc)
    {
        if (!Enum.IsDefined(request.Owner) || !Enum.IsDefined(request.Kind))
        {
            return WinRackResult.Fail<ShortcutEntry>(
                WinRackErrorCode.ValidationFailed,
                "Invalid shortcut owner or target kind.");
        }

        ShortcutScoopScope? scoopScope = null;
        string? scoopAppName = null;
        if (request.Owner == ShortcutOwner.ScoopManaged)
        {
            if (request.ScoopScope is null ||
                !Enum.IsDefined(request.ScoopScope.Value) ||
                string.IsNullOrWhiteSpace(request.ScoopAppName))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.ValidationFailed,
                    "ScoopManaged shortcuts must specify both ScoopScope and ScoopAppName.");
            }

            scoopScope = request.ScoopScope.Value;
            scoopAppName = request.ScoopAppName.Trim();
        }

        var collisionReport = _collisionDetector.CheckAlias(request.Alias, existingEntries, existingEntry?.AliasId);
        if (collisionReport.HasCollision &&
            (collisionReport.IsHardBlock || !request.AllowShadowedAlias))
        {
            var parameters = collisionReport.ShadowingPaths.Count > 0
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["shadowingPaths"] = string.Join(';', collisionReport.ShadowingPaths),
                }
                : null;
            return WinRackResult.Fail<ShortcutEntry>(
                collisionReport.ErrorCode,
                collisionReport.Detail ?? "Alias validation failed.",
                parameters);
        }

        var targetNormalization = NormalizeValidatedTarget(request);
        if (!targetNormalization.TryGetSuccess(out var normalized))
        {
            targetNormalization.TryGetFailure(out var normFailure);
            return WinRackResult.Fail<ShortcutEntry>(normFailure.Code, normFailure.Detail, normFailure.Parameters);
        }

        var aliasId = existingEntry?.AliasId ?? Guid.NewGuid().ToString("N");
        return WinRackResult.Ok(new ShortcutEntry(
            aliasId,
            collisionReport.Alias,
            request.Owner,
            scoopScope,
            scoopAppName,
            request.Kind,
            normalized.TargetPath,
            normalized.Arguments,
            normalized.WorkingDirectory,
            normalized.IconPath,
            createdAtUtc));
    }

    private static WinRackResult<(string TargetPath, string? Arguments, string? WorkingDirectory, string? IconPath)>
        NormalizeValidatedTarget(ShortcutUpsertRequest request)
    {
        if (request.Kind == ShortcutTargetKind.Url)
        {
            if (!NativeShortcutFileService.TryValidateHttpUrl(request.TargetPath, out var validUrl))
            {
                return WinRackResult.Fail<(string, string?, string?, string?)>(
                    WinRackErrorCode.UnsupportedShortcutTarget,
                    "URL shortcuts require a valid http:// or https:// address.");
            }

            if (!ValidateOptionalLocalPath(request.IconPath, out var urlIconPath))
            {
                return WinRackResult.Fail<(string, string?, string?, string?)>(
                    WinRackErrorCode.ValidationFailed,
                    "Icon path must be a valid local drive-rooted path.");
            }

            return WinRackResult.Ok<(string, string?, string?, string?)>((validUrl, null, null, urlIconPath));
        }

        if (request.TargetPath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
            request.TargetPath.Contains("AppsFolder", StringComparison.OrdinalIgnoreCase))
        {
            return WinRackResult.Fail<(string, string?, string?, string?)>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Shell namespace targets such as shell:AppsFolder are not supported.");
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(request.TargetPath, out var localTarget))
        {
            return WinRackResult.Fail<(string, string?, string?, string?)>(
                WinRackErrorCode.ValidationFailed,
                "Shortcut target must be a valid local drive-rooted path.");
        }

        var preservedTarget = NativeShortcutFileService.NormalizeScoopVersionedPath(localTarget, out _);

        string? workingDir = null;
        if (request.Kind == ShortcutTargetKind.Executable &&
            !ValidateOptionalLocalPath(request.WorkingDirectory, out workingDir))
        {
            return WinRackResult.Fail<(string, string?, string?, string?)>(
                WinRackErrorCode.ValidationFailed,
                "Working directory must be a valid local drive-rooted path.");
        }

        if (!ValidateOptionalLocalPath(request.IconPath, out var iconPath))
        {
            return WinRackResult.Fail<(string, string?, string?, string?)>(
                WinRackErrorCode.ValidationFailed,
                "Icon path must be a valid local drive-rooted path.");
        }

        var args = request.Kind == ShortcutTargetKind.Executable && !string.IsNullOrWhiteSpace(request.Arguments)
            ? request.Arguments.Trim()
            : null;

        return WinRackResult.Ok<(string, string?, string?, string?)>((preservedTarget, args, workingDir, iconPath));
    }

    private async ValueTask<WinRackResult<ShortcutCatalogLoadResult>> RecoverCorruptWithLockAsync(
        string shortcutsPath,
        string reason,
        CancellationToken cancellationToken)
    {
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.shortcut.recover-corrupt",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            if (!File.Exists(shortcutsPath))
            {
                var existingBackup = FindLatestCorruptBackupPath();
                return WinRackResult.Ok(new ShortcutCatalogLoadResult(
                    ShortcutsDocument.CreateEmpty(),
                    IsReadOnlyDegraded: existingBackup is not null,
                    CorruptBackupPath: existingBackup,
                    DiagnosticDetail: reason));
            }

            var recheck = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken).ConfigureAwait(false);
            if (recheck.Status == CatalogParseStatus.Valid)
            {
                return WinRackResult.Ok(new ShortcutCatalogLoadResult(recheck.Document!));
            }

            if (recheck.Status == CatalogParseStatus.UnsupportedSchema)
            {
                return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                    WinRackErrorCode.UnsupportedSchemaVersion,
                    recheck.Reason!);
            }

            if (recheck.Status == CatalogParseStatus.IoError)
            {
                return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                    WinRackErrorCode.GeneralError,
                    recheck.Reason!);
            }

            var backupPath = BackupCorruptFileUnderLock(shortcutsPath);
            return WinRackResult.Ok(new ShortcutCatalogLoadResult(
                ShortcutsDocument.CreateEmpty(),
                IsReadOnlyDegraded: true,
                CorruptBackupPath: backupPath,
                DiagnosticDetail: recheck.Reason));
        }
    }

    private static async ValueTask<CatalogParseOutcome> ReadAndValidateCatalogFileAsync(
        string shortcutsPath,
        CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                shortcutsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            var readResult = await TryReadBoundedBytesAsync(stream, MaxShortcutsFileBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!readResult.Success)
            {
                return new CatalogParseOutcome(
                    CatalogParseStatus.Corrupt,
                    null,
                    $"shortcuts.json exceeds the {MaxShortcutsFileBytes}-byte safety limit.");
            }

            bytes = readResult.Bytes!;
        }
        catch (IOException ex)
        {
            return new CatalogParseOutcome(CatalogParseStatus.IoError, null, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new CatalogParseOutcome(CatalogParseStatus.IoError, null, ex.Message);
        }

        if (bytes.Length == 0)
        {
            return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, "shortcuts.json is empty.");
        }

        try
        {
            var document = JsonSerializer.Deserialize(bytes, LauncherJsonContext.Default.ShortcutsDocument);
            if (document is null || document.Items is null)
            {
                return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, "shortcuts.json deserialized to null.");
            }

            if (document.SchemaVersion > ShortcutsDocument.CurrentSchemaVersion)
            {
                return new CatalogParseOutcome(
                    CatalogParseStatus.UnsupportedSchema,
                    null,
                    $"shortcuts.json uses unsupported schema version {document.SchemaVersion}.");
            }

            if (document.SchemaVersion <= 0)
            {
                return new CatalogParseOutcome(
                    CatalogParseStatus.Corrupt,
                    null,
                    $"shortcuts.json contains invalid schema version {document.SchemaVersion}.");
            }

            if (document.Items.Any(static item =>
                    item is null ||
                    string.IsNullOrWhiteSpace(item.AliasId) ||
                    string.IsNullOrWhiteSpace(item.Alias) ||
                    string.IsNullOrWhiteSpace(item.TargetPath) ||
                    !Enum.IsDefined(item.Owner) ||
                    !Enum.IsDefined(item.Kind)))
            {
                return new CatalogParseOutcome(
                    CatalogParseStatus.Corrupt,
                    null,
                    "shortcuts.json contains malformed item entries.");
            }

            return new CatalogParseOutcome(CatalogParseStatus.Valid, document, null);
        }
        catch (JsonException ex)
        {
            return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, ex.Message);
        }
    }

    private string BackupCorruptFileUnderLock(string shortcutsPath)
    {
        var directory = Path.GetDirectoryName(shortcutsPath) ?? _pathProvider.DataRoot;
        var timestamp = _timeProvider.GetUtcNow().ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(directory, $"shortcuts.corrupt-{timestamp}.bak");
        var suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = Path.Combine(directory, $"shortcuts.corrupt-{timestamp}-{suffix}.bak");
            suffix++;
        }

        File.Move(shortcutsPath, backupPath, overwrite: false);
        return backupPath;
    }

    private string? FindLatestCorruptBackupPath()
    {
        if (!Directory.Exists(_pathProvider.DataRoot))
        {
            return null;
        }

        return Directory.EnumerateFiles(_pathProvider.DataRoot, CorruptBackupGlob, SearchOption.TopDirectoryOnly)
            .OrderByDescending(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static bool TargetExistsOnSystem(ShortcutEntry entry)
    {
        if (entry.Kind == ShortcutTargetKind.Url)
        {
            return NativeShortcutFileService.TryValidateHttpUrl(entry.TargetPath, out _);
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(entry.TargetPath, out var safeTarget))
        {
            return false;
        }

        return entry.Kind == ShortcutTargetKind.Directory
            ? Directory.Exists(safeTarget)
            : File.Exists(safeTarget);
    }

    private static string NormalizeComparisonTarget(ShortcutTargetKind kind, string targetPath)
    {
        if (kind == ShortcutTargetKind.Url)
        {
            return NativeShortcutFileService.TryValidateHttpUrl(targetPath, out var uri) ? uri : targetPath.Trim();
        }

        var normalized = NativeShortcutFileService.NormalizeScoopVersionedPath(targetPath, out _);
        return normalized.Length > 3
            ? normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : normalized;
    }

    private static bool ValidateOptionalLocalPath(string? candidate, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            normalized = null;
            return true;
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(candidate, out var safePath))
        {
            normalized = null;
            return false;
        }

        normalized = safePath;
        return true;
    }

    private static int FindEntryIndex(IReadOnlyList<ShortcutEntry> items, string aliasId)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].AliasId, aliasId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static void RestoreFileAfterFailedSave(bool sameFilePath, string newFilePath, byte[]? priorBytes)
    {
        if (!sameFilePath || priorBytes is null)
        {
            TryDeleteFileSilent(newFilePath);
            return;
        }

        try
        {
            AtomicFileWriter.Default.WriteAllBytesSync(newFilePath, priorBytes);
        }
        catch (IOException)
        {
            // Best-effort rollback of previous shortcut file bytes.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort rollback of previous shortcut file bytes.
        }
    }

    private static async ValueTask<(bool Success, byte[]? Bytes)> TryReadBoundedBytesAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(maxBytes + 1, 16 * 1024)];
        using var memory = new MemoryStream();
        var total = 0;

        while (true)
        {
            var remaining = maxBytes + 1 - total;
            var toRead = Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return (false, null);
            }

            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return (true, memory.ToArray());
    }

    private static void TryDeleteFileSilent(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of managed shortcut file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of managed shortcut file.
        }
    }

    private enum CatalogParseStatus
    {
        Valid = 0,
        Corrupt = 1,
        UnsupportedSchema = 2,
        IoError = 3,
    }

    private readonly record struct CatalogParseOutcome(
        CatalogParseStatus Status,
        ShortcutsDocument? Document,
        string? Reason);
}
