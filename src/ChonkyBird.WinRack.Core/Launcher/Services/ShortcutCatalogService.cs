using System.Globalization;
using System.Security;
using System.Text;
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
            return WinRackResult.Ok(BuildMissingManifestLoadResult());
        }

        var readOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken).ConfigureAwait(false);
        if (readOutcome.Status == CatalogParseStatus.Valid)
        {
            if (!HasPendingStagedRecovery())
            {
                return WinRackResult.Ok(new ShortcutCatalogLoadResult(readOutcome.Document!));
            }

            var recoverLock = await _lockManager.AcquireAsync(
                LockDomain.Launcher,
                "launcher.shortcut.recover-staged",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!recoverLock.TryGetSuccess(out var recoverLease))
            {
                recoverLock.TryGetFailure(out var recoverLockFailure);
                return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                    recoverLockFailure.Code,
                    recoverLockFailure.Detail,
                    recoverLockFailure.Parameters);
            }

            await using (recoverLease.ConfigureAwait(false))
            {
                if (!File.Exists(shortcutsPath))
                {
                    return WinRackResult.Ok(BuildMissingManifestLoadResult());
                }

                var reloadOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken)
                    .ConfigureAwait(false);
                if (reloadOutcome.Status == CatalogParseStatus.Valid)
                {
                    var recoverResult = await RecoverOrphanedStagedFilesUnlockedAsync(
                        reloadOutcome.Document!,
                        cancellationToken).ConfigureAwait(false);
                    if (recoverResult.TryGetFailure(out var recoverFailure))
                    {
                        return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                            recoverFailure.Code,
                            recoverFailure.Detail,
                            recoverFailure.Parameters);
                    }

                    return WinRackResult.Ok(new ShortcutCatalogLoadResult(reloadOutcome.Document!));
                }

                return ResolveCorruptOrErrorUnderLock(shortcutsPath, reloadOutcome);
            }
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

    private ShortcutCatalogLoadResult BuildMissingManifestLoadResult()
    {
        var existingBackup = FindLatestCorruptBackupPath();
        return existingBackup is not null
            ? new ShortcutCatalogLoadResult(
                ShortcutsDocument.CreateEmpty(),
                IsReadOnlyDegraded: true,
                CorruptBackupPath: existingBackup,
                DiagnosticDetail: "Catalog is in read-only recovery mode after previous corruption backup.")
            : new ShortcutCatalogLoadResult(ShortcutsDocument.CreateEmpty());
    }

    private WinRackResult<ShortcutCatalogLoadResult> ResolveCorruptOrErrorUnderLock(
        string shortcutsPath,
        CatalogParseOutcome outcome)
    {
        if (outcome.Status == CatalogParseStatus.UnsupportedSchema)
        {
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                WinRackErrorCode.UnsupportedSchemaVersion,
                outcome.Reason!);
        }

        if (outcome.Status == CatalogParseStatus.IoError)
        {
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                WinRackErrorCode.GeneralError,
                outcome.Reason!);
        }

        var backupResult = BackupCorruptFileUnderLock(shortcutsPath);
        if (!backupResult.TryGetSuccess(out var backupPath))
        {
            backupResult.TryGetFailure(out var backupFailure);
            return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                backupFailure.Code,
                backupFailure.Detail,
                backupFailure.Parameters);
        }

        return WinRackResult.Ok(new ShortcutCatalogLoadResult(
            ShortcutsDocument.CreateEmpty(),
            IsReadOnlyDegraded: true,
            CorruptBackupPath: backupPath,
            DiagnosticDetail: outcome.Reason));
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

            if (!TryGetContainedShortcutFilePath(newEntry.Alias, newEntry.Kind, out var shortcutFilePath))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.InvalidAlias,
                    "Derived shortcut path escaped WinRack run directory.");
            }

            if (File.Exists(shortcutFilePath))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.ValidationFailed,
                    $"Shortcut file '{shortcutFilePath}' already exists in run/; choose another alias or remove the unmanaged file first.");
            }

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
            WinRackResult saveResult;
            try
            {
                saveResult = await SaveDocumentUnlockedAsync(updatedDoc, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFileSilent(shortcutFilePath);
                throw;
            }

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
                newEntry.TargetPath).ConfigureAwait(false);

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

            if (!TryGetContainedShortcutFilePath(existingEntry.Alias, existingEntry.Kind, out var oldFilePath) ||
                !TryGetContainedShortcutFilePath(updatedEntry.Alias, updatedEntry.Kind, out var newFilePath))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.InvalidAlias,
                    "Derived shortcut path escaped WinRack run directory.");
            }

            var sameFilePath = string.Equals(oldFilePath, newFilePath, StringComparison.OrdinalIgnoreCase);
            if (!sameFilePath && File.Exists(newFilePath))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.ValidationFailed,
                    $"Shortcut file '{newFilePath}' already exists in run/; choose another alias or remove the unmanaged file first.");
            }

            byte[]? priorBytes = null;
            if (sameFilePath && File.Exists(oldFilePath))
            {
                var priorRead = await TryReadBoundedFileBytesAsync(oldFilePath, MaxShortcutsFileBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (!priorRead.TryGetSuccess(out priorBytes))
                {
                    priorRead.TryGetFailure(out var readFailure);
                    return WinRackResult.Fail<ShortcutEntry>(readFailure.Code, readFailure.Detail, readFailure.Parameters);
                }
            }

            List<(string Original, string Staged)> stagedOldFiles = [];
            if (!sameFilePath && File.Exists(oldFilePath))
            {
                var stageResult = TryStageFilesForDeletion([oldFilePath], out stagedOldFiles);
                if (stageResult.TryGetFailure(out var stageFailure))
                {
                    return WinRackResult.Fail<ShortcutEntry>(stageFailure.Code, stageFailure.Detail, stageFailure.Parameters);
                }
            }

            var fileResult = _shortcutFileService.CreateOrUpdateShortcut(
                newFilePath,
                updatedEntry.Kind,
                updatedEntry.TargetPath,
                updatedEntry.Arguments,
                updatedEntry.WorkingDirectory,
                updatedEntry.IconPath);
            if (fileResult.TryGetFailure(out var fileFailure))
            {
                RestoreStagedFiles(stagedOldFiles);
                return WinRackResult.Fail<ShortcutEntry>(fileFailure.Code, fileFailure.Detail, fileFailure.Parameters);
            }

            var updatedItems = new ShortcutEntry[document.Items.Count];
            for (var i = 0; i < document.Items.Count; i++)
            {
                updatedItems[i] = i == index ? updatedEntry : document.Items[i];
            }

            WinRackResult saveResult;
            try
            {
                saveResult = await SaveDocumentUnlockedAsync(document with { Items = updatedItems }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                RestoreFileAfterFailedSave(sameFilePath, newFilePath, priorBytes);
                RestoreStagedFiles(stagedOldFiles);
                throw;
            }

            if (saveResult.TryGetFailure(out var saveFailure))
            {
                RestoreFileAfterFailedSave(sameFilePath, newFilePath, priorBytes);
                RestoreStagedFiles(stagedOldFiles);
                return WinRackResult.Fail<ShortcutEntry>(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
            }

            CleanupStagedFiles(stagedOldFiles);

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.update",
                updatedEntry.Alias,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                updatedEntry.TargetPath).ConfigureAwait(false);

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

            if (!TryGetContainedShortcutFilePath(target.Alias, target.Kind, out var shortcutFilePath))
            {
                return WinRackResult.Fail<ShortcutEntry>(
                    WinRackErrorCode.InvalidAlias,
                    "Derived shortcut path escaped WinRack run directory.");
            }

            var stageResult = TryStageFilesForDeletion([shortcutFilePath], out var stagedFiles);
            if (stageResult.TryGetFailure(out var stageFailure))
            {
                return WinRackResult.Fail<ShortcutEntry>(stageFailure.Code, stageFailure.Detail, stageFailure.Parameters);
            }

            var remaining = new ShortcutEntry[document.Items.Count - 1];
            var writeIdx = 0;
            for (var i = 0; i < document.Items.Count; i++)
            {
                if (i != index)
                {
                    remaining[writeIdx++] = document.Items[i];
                }
            }

            WinRackResult saveResult;
            try
            {
                saveResult = await SaveDocumentUnlockedAsync(document with { Items = remaining }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                RestoreStagedFiles(stagedFiles);
                throw;
            }

            if (saveResult.TryGetFailure(out var saveFailure))
            {
                RestoreStagedFiles(stagedFiles);
                return WinRackResult.Fail<ShortcutEntry>(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
            }

            CleanupStagedFiles(stagedFiles);

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.remove",
                target.Alias,
                AuditOutcome.Success,
                WinRackErrorCode.None).ConfigureAwait(false);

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
            List<string> pathsToStage = [];

            foreach (var item in document.Items)
            {
                var matches = item.Owner == ShortcutOwner.ScoopManaged &&
                              string.Equals(item.ScoopAppName, normalizedAppName, StringComparison.OrdinalIgnoreCase) &&
                              (scoopScope is null || item.ScoopScope == scoopScope);
                if (matches)
                {
                    if (!TryGetContainedShortcutFilePath(item.Alias, item.Kind, out var containedPath))
                    {
                        return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                            WinRackErrorCode.InvalidAlias,
                            "Derived shortcut path escaped WinRack run directory.");
                    }

                    removed.Add(item);
                    pathsToStage.Add(containedPath);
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

            var stageResult = TryStageFilesForDeletion(pathsToStage, out var stagedFiles);
            if (stageResult.TryGetFailure(out var stageFailure))
            {
                return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                    stageFailure.Code,
                    stageFailure.Detail,
                    stageFailure.Parameters);
            }

            WinRackResult saveResult;
            try
            {
                saveResult = await SaveDocumentUnlockedAsync(document with { Items = kept }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                RestoreStagedFiles(stagedFiles);
                throw;
            }

            if (saveResult.TryGetFailure(out var saveFailure))
            {
                RestoreStagedFiles(stagedFiles);
                return WinRackResult.Fail<IReadOnlyList<ShortcutEntry>>(
                    saveFailure.Code,
                    saveFailure.Detail,
                    saveFailure.Parameters);
            }

            CleanupStagedFiles(stagedFiles);

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.shortcut.remove-scoop-app",
                normalizedAppName,
                AuditOutcome.Success,
                WinRackErrorCode.None,
                $"Removed {removed.Count} shortcut(s).").ConfigureAwait(false);

            return WinRackResult.Ok<IReadOnlyList<ShortcutEntry>>(removed);
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>>> InspectHealthAsync(
        CancellationToken cancellationToken = default)
    {
        var shortcutsPath = _pathProvider.ShortcutsFilePath;
        if (!File.Exists(shortcutsPath))
        {
            var existingBackup = FindLatestCorruptBackupPath();
            if (existingBackup is not null)
            {
                return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"Shortcuts catalog is in read-only recovery mode with backup '{existingBackup}'.");
            }

            return WinRackResult.Ok<IReadOnlyList<ShortcutDiagnosticItem>>([]);
        }

        // Read-only health inspection MUST NOT mutate or relocate corrupt manifests.
        var readOutcome = await ReadAndValidateCatalogFileAsync(shortcutsPath, cancellationToken).ConfigureAwait(false);
        if (readOutcome.Status == CatalogParseStatus.UnsupportedSchema)
        {
            return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                WinRackErrorCode.UnsupportedSchemaVersion,
                readOutcome.Reason!);
        }

        if (readOutcome.Status == CatalogParseStatus.IoError)
        {
            return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                WinRackErrorCode.GeneralError,
                readOutcome.Reason!);
        }

        if (readOutcome.Status == CatalogParseStatus.Corrupt)
        {
            return WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                WinRackErrorCode.ConfigCorrupted,
                readOutcome.Reason ?? "Shortcuts catalog is corrupted.");
        }

        var items = readOutcome.Document!.Items;
        var diagnostics = new ShortcutDiagnosticItem[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            diagnostics[i] = InspectEntryHealth(items[i]);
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

                if (readOutcome.Status == CatalogParseStatus.IoError)
                {
                    return WinRackResult.Fail<ShortcutsDocument>(
                        WinRackErrorCode.GeneralError,
                        readOutcome.Reason!);
                }

                if (readOutcome.Status == CatalogParseStatus.Valid)
                {
                    return WinRackResult.Fail<ShortcutsDocument>(
                        WinRackErrorCode.ValidationFailed,
                        "Shortcuts catalog is valid; reset applies only when the catalog is corrupted.");
                }

                var backupResult = BackupCorruptFileUnderLock(shortcutsPath);
                if (backupResult.TryGetFailure(out var backupFailure))
                {
                    return WinRackResult.Fail<ShortcutsDocument>(
                        backupFailure.Code,
                        backupFailure.Detail,
                        backupFailure.Parameters);
                }
            }
            else if (FindLatestCorruptBackupPath() is null)
            {
                return WinRackResult.Fail<ShortcutsDocument>(
                    WinRackErrorCode.ValidationFailed,
                    "No corrupted shortcuts catalog or recovery backup exists to reset.");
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
                WinRackErrorCode.None).ConfigureAwait(false);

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
            var recoverResult = await RecoverOrphanedStagedFilesUnlockedAsync(readOutcome.Document!, cancellationToken)
                .ConfigureAwait(false);
            if (recoverResult.TryGetFailure(out var recoverFailure))
            {
                return WinRackResult.Fail<ShortcutsDocument>(
                    recoverFailure.Code,
                    recoverFailure.Detail,
                    recoverFailure.Parameters);
            }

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

        var backupResult = BackupCorruptFileUnderLock(shortcutsPath);
        if (!backupResult.TryGetSuccess(out var backupPath))
        {
            backupResult.TryGetFailure(out var backupFailure);
            return WinRackResult.Fail<ShortcutsDocument>(
                backupFailure.Code,
                backupFailure.Detail,
                backupFailure.Parameters);
        }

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

    internal bool TryGetContainedShortcutFilePath(string alias, ShortcutTargetKind kind, out string shortcutFilePath)
    {
        shortcutFilePath = string.Empty;
        if (!AliasCollisionDetector.IsValidAliasSyntax(alias) ||
            !LocalPathGuard.TryNormalizeLocalPath(_pathProvider.RunDirectory, out var normalizedRunDir))
        {
            return false;
        }

        var trimmedRunDir = normalizedRunDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var ext = kind == ShortcutTargetKind.Url ? ".url" : ".lnk";
        var fullCandidate = Path.GetFullPath(Path.Combine(trimmedRunDir, $"{alias}{ext}"));
        var parentDir = Path.GetDirectoryName(fullCandidate);

        if (!string.Equals(parentDir, trimmedRunDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        shortcutFilePath = fullCandidate;
        return true;
    }

    internal ShortcutDiagnosticItem InspectEntryHealth(ShortcutEntry entry)
    {
        if (!TryGetContainedShortcutFilePath(entry.Alias, entry.Kind, out var shortcutFilePath))
        {
            return new ShortcutDiagnosticItem(
                entry,
                ShortcutHealthStatus.ShortcutFileMissing,
                _pathProvider.RunDirectory,
                Detail: $"Alias '{entry.Alias}' failed containment validation.");
        }

        var targetProbe = ProbeTargetStatus(entry);
        if (targetProbe != ShortcutHealthStatus.Healthy)
        {
            var reason = targetProbe == ShortcutHealthStatus.TargetInaccessible
                ? $"Target '{entry.TargetPath}' is currently inaccessible."
                : $"Target '{entry.TargetPath}' does not exist or is invalid.";
            return new ShortcutDiagnosticItem(
                entry,
                targetProbe,
                shortcutFilePath,
                Detail: reason);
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
        var comparison = entry.Kind == ShortcutTargetKind.Url
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        if (!string.Equals(expectedTarget, actualTarget, comparison))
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

    internal enum ShortcutFileMatchStatus
    {
        Matches = 0,
        TargetMismatch = 1,
        Unreadable = 2,
    }

    private string StagedDeletesDirectory => Path.Combine(_pathProvider.DataRoot, "staged");

    private string StagedDeletesTrackerPath => Path.Combine(_pathProvider.DataRoot, "shortcuts.staged");

    internal WinRackResult TryStageFilesForDeletion(
        IReadOnlyList<string> filePaths,
        out List<(string Original, string Staged)> stagedFiles)
    {
        stagedFiles = [];
        try
        {
            var planned = new List<(string Original, string Staged)>(filePaths.Count);
            foreach (var filePath in filePaths)
            {
                if (!File.Exists(filePath))
                {
                    continue;
                }

                var ext = Path.GetExtension(filePath);
                planned.Add((filePath, Path.Combine(StagedDeletesDirectory, $"{Guid.NewGuid():N}{ext}")));
            }

            if (planned.Count == 0)
            {
                return WinRackResult.Ok();
            }

            Directory.CreateDirectory(StagedDeletesDirectory);
            WriteStagedDeletesTracker(planned);

            foreach (var (original, staged) in planned)
            {
                File.Move(original, staged, overwrite: false);
                stagedFiles.Add((original, staged));
            }

            return WinRackResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            RestoreStagedFiles(stagedFiles);
            stagedFiles.Clear();
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    internal void RestoreStagedFiles(IReadOnlyList<(string Original, string Staged)> stagedFiles)
    {
        var allCleared = true;
        for (var i = stagedFiles.Count - 1; i >= 0; i--)
        {
            if (!TryRestoreSingleStagedFile(stagedFiles[i]))
            {
                allCleared = false;
            }
        }

        if (allCleared)
        {
            TryDeleteFileSilent(StagedDeletesTrackerPath);
        }
    }

    internal static bool TryRestoreSingleStagedFile((string Original, string Staged) stagedFile)
    {
        var (original, staged) = stagedFile;
        try
        {
            if (File.Exists(staged) && !File.Exists(original))
            {
                File.Move(staged, original, overwrite: false);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal void CleanupStagedFiles(IReadOnlyList<(string Original, string Staged)> stagedFiles)
    {
        foreach (var (_, staged) in stagedFiles)
        {
            TryDeleteFileSilent(staged);
        }

        if (!stagedFiles.Any(pair => File.Exists(pair.Staged)))
        {
            TryDeleteFileSilent(StagedDeletesTrackerPath);
        }
    }

    internal void WriteStagedDeletesTracker(IReadOnlyList<(string Original, string Staged)> stagedFiles)
    {
        if (stagedFiles.Count == 0)
        {
            TryDeleteFileSilent(StagedDeletesTrackerPath);
            return;
        }

        var content = string.Join('\n', stagedFiles.Select(static pair => $"{pair.Original}|{pair.Staged}"));
        _atomicFileWriter.WriteAllBytesSync(StagedDeletesTrackerPath, Encoding.UTF8.GetBytes(content));
    }

    internal static ShortcutFileMatchStatus InspectStagedFileMatch(
        ShortcutEntry entry,
        string shortcutFilePath,
        out string? actualTarget,
        out string? readError)
    {
        actualTarget = null;
        readError = null;
        var readResult = NativeShortcutFileService.ReadShortcut(shortcutFilePath);
        if (!readResult.TryGetSuccess(out var metadata))
        {
            readResult.TryGetFailure(out var failure);
            readError = failure.Detail;
            return ShortcutFileMatchStatus.Unreadable;
        }

        actualTarget = metadata.TargetPath;
        var expectedIsUrl = entry.Kind == ShortcutTargetKind.Url;
        var actualIsUrl = metadata.Kind == ShortcutTargetKind.Url;
        if (expectedIsUrl != actualIsUrl)
        {
            return ShortcutFileMatchStatus.TargetMismatch;
        }

        var expectedTarget = NormalizeComparisonTarget(entry.Kind, entry.TargetPath);
        var parsedTarget = NormalizeComparisonTarget(entry.Kind, metadata.TargetPath);
        var comparison = expectedIsUrl ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.Equals(expectedTarget, parsedTarget, comparison))
        {
            return ShortcutFileMatchStatus.TargetMismatch;
        }

        if (!expectedIsUrl &&
            !string.Equals(entry.Arguments ?? string.Empty, metadata.Arguments ?? string.Empty, StringComparison.Ordinal))
        {
            return ShortcutFileMatchStatus.TargetMismatch;
        }

        return ShortcutFileMatchStatus.Matches;
    }

    internal async ValueTask<WinRackResult> RecoverOrphanedStagedFilesUnlockedAsync(
        ShortcutsDocument document,
        CancellationToken cancellationToken)
    {
        var trackerPath = StagedDeletesTrackerPath;
        if (!File.Exists(trackerPath))
        {
            return WinRackResult.Ok();
        }

        var readResult = await TryReadBoundedFileBytesAsync(trackerPath, MaxShortcutsFileBytes, cancellationToken)
            .ConfigureAwait(false);
        if (!readResult.TryGetSuccess(out var trackerBytes))
        {
            readResult.TryGetFailure(out var readFailure);
            return WinRackResult.Fail(readFailure.Code, readFailure.Detail, readFailure.Parameters);
        }

        var referencedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Items)
        {
            if (TryGetContainedShortcutFilePath(item.Alias, item.Kind, out var containedPath))
            {
                referencedPaths.Add(containedPath);
            }
        }

        var rawText = Encoding.UTF8.GetString(trackerBytes);
        try
        {
            foreach (var rawLine in rawText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var sep = rawLine.IndexOf('|');
                if (sep <= 0 || sep >= rawLine.Length - 1)
                {
                    continue;
                }

                var originalPath = rawLine[..sep];
                var stagedPath = rawLine[(sep + 1)..];
                if (!IsDirectChildPath(_pathProvider.RunDirectory, originalPath) ||
                    !IsDirectChildPath(StagedDeletesDirectory, stagedPath))
                {
                    continue;
                }

                if (!File.Exists(stagedPath))
                {
                    continue;
                }

                if (referencedPaths.Contains(originalPath) && !File.Exists(originalPath))
                {
                    File.Move(stagedPath, originalPath, overwrite: false);
                }
                else
                {
                    File.Delete(stagedPath);
                }
            }

            if (File.Exists(trackerPath))
            {
                File.Delete(trackerPath);
            }

            return WinRackResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private bool HasPendingStagedRecovery()
    {
        try
        {
            return File.Exists(StagedDeletesTrackerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static bool IsDirectChildPath(string directoryPath, string candidatePath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(directoryPath, out var normalizedDir) ||
            !LocalPathGuard.TryNormalizeLocalPath(candidatePath, out var normalizedCandidate))
        {
            return false;
        }

        var trimmedDir = normalizedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parentDir = Path.GetDirectoryName(normalizedCandidate);
        return string.Equals(parentDir, trimmedDir, StringComparison.OrdinalIgnoreCase);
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

        if (NativeShortcutFileService.IsUnsupportedShellTarget(request.TargetPath))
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

            var backupResult = BackupCorruptFileUnderLock(shortcutsPath);
            if (!backupResult.TryGetSuccess(out var backupPath))
            {
                backupResult.TryGetFailure(out var backupFailure);
                return WinRackResult.Fail<ShortcutCatalogLoadResult>(
                    backupFailure.Code,
                    backupFailure.Detail,
                    backupFailure.Parameters);
            }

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
        var readResult = await TryReadBoundedFileBytesAsync(shortcutsPath, MaxShortcutsFileBytes, cancellationToken)
            .ConfigureAwait(false);
        if (!readResult.TryGetSuccess(out var bytes))
        {
            readResult.TryGetFailure(out var failure);
            var status = failure.Code == WinRackErrorCode.ConfigCorrupted
                ? CatalogParseStatus.Corrupt
                : CatalogParseStatus.IoError;
            return new CatalogParseOutcome(status, null, failure.Detail);
        }

        if (bytes.Length == 0)
        {
            return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, "shortcuts.json is empty.");
        }

        try
        {
            using (var rawDoc = JsonDocument.Parse(bytes))
            {
                if (rawDoc.RootElement.ValueKind != JsonValueKind.Object ||
                    !rawDoc.RootElement.TryGetProperty("schemaVersion", out var versionElement) ||
                    versionElement.ValueKind != JsonValueKind.Number ||
                    !versionElement.TryGetInt32(out var rawVersion))
                {
                    return new CatalogParseOutcome(
                        CatalogParseStatus.Corrupt,
                        null,
                        "shortcuts.json is missing a valid numeric schemaVersion property.");
                }

                if (rawVersion > ShortcutsDocument.CurrentSchemaVersion)
                {
                    return new CatalogParseOutcome(
                        CatalogParseStatus.UnsupportedSchema,
                        null,
                        $"shortcuts.json uses unsupported schema version {rawVersion}.");
                }

                if (rawVersion <= 0)
                {
                    return new CatalogParseOutcome(
                        CatalogParseStatus.Corrupt,
                        null,
                        $"shortcuts.json contains invalid schema version {rawVersion}.");
                }
            }

            var document = JsonSerializer.Deserialize(bytes, LauncherJsonContext.Default.ShortcutsDocument);
            if (document is null || document.Items is null)
            {
                return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, "shortcuts.json deserialized to null.");
            }

            var seenAliasIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (document.Items.Any(item =>
                item is null ||
                string.IsNullOrWhiteSpace(item.AliasId) ||
                !AliasCollisionDetector.IsValidAliasSyntax(item.Alias) ||
                string.IsNullOrWhiteSpace(item.TargetPath) ||
                !Enum.IsDefined(item.Owner) ||
                !Enum.IsDefined(item.Kind) ||
                (item.Owner == ShortcutOwner.ScoopManaged &&
                 (item.ScoopScope is null ||
                  !Enum.IsDefined(item.ScoopScope.Value) ||
                  string.IsNullOrWhiteSpace(item.ScoopAppName))) ||
                !seenAliasIds.Add(item.AliasId) ||
                !seenAliases.Add(item.Alias)))
            {
                return new CatalogParseOutcome(
                    CatalogParseStatus.Corrupt,
                    null,
                    "shortcuts.json contains invalid or duplicate alias entries.");
            }

            return new CatalogParseOutcome(CatalogParseStatus.Valid, document, null);
        }
        catch (JsonException ex)
        {
            return new CatalogParseOutcome(CatalogParseStatus.Corrupt, null, ex.Message);
        }
    }

    private WinRackResult<string> BackupCorruptFileUnderLock(string shortcutsPath)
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

        try
        {
            File.Move(shortcutsPath, backupPath, overwrite: false);
            return WinRackResult.Ok(backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.GeneralError, ex.Message);
        }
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

    private static ShortcutHealthStatus ProbeTargetStatus(ShortcutEntry entry)
    {
        if (entry.Kind == ShortcutTargetKind.Url)
        {
            return NativeShortcutFileService.TryValidateHttpUrl(entry.TargetPath, out _)
                ? ShortcutHealthStatus.Healthy
                : ShortcutHealthStatus.TargetMissing;
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(entry.TargetPath, out var safeTarget))
        {
            return ShortcutHealthStatus.TargetMissing;
        }

        try
        {
            var drive = new DriveInfo(safeTarget[..1]);
            if (!drive.IsReady)
            {
                return ShortcutHealthStatus.TargetInaccessible;
            }

            var attrs = File.GetAttributes(safeTarget);
            var isDirectory = (attrs & FileAttributes.Directory) != 0;
            if (entry.Kind == ShortcutTargetKind.Directory)
            {
                return isDirectory ? ShortcutHealthStatus.Healthy : ShortcutHealthStatus.TargetMissing;
            }

            return !isDirectory ? ShortcutHealthStatus.Healthy : ShortcutHealthStatus.TargetMissing;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ShortcutHealthStatus.TargetMissing;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return ShortcutHealthStatus.TargetInaccessible;
        }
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

    private static async ValueTask<WinRackResult<byte[]>> TryReadBoundedFileBytesAsync(
        string filePath,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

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
                    return WinRackResult.Fail<byte[]>(
                        WinRackErrorCode.ConfigCorrupted,
                        $"File '{Path.GetFileName(filePath)}' exceeds the {maxBytes}-byte safety limit.");
                }

                await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return WinRackResult.Ok(memory.ToArray());
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<byte[]>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<byte[]>(WinRackErrorCode.GeneralError, ex.Message);
        }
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
            // Best-effort cleanup of staged/uncommitted shortcut file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of staged/uncommitted shortcut file.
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
