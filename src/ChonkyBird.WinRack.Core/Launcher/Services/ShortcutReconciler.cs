using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;

namespace ChonkyBird.WinRack.Core.Launcher.Services;

/// <summary>
/// Reconciles WinRack's <c>shortcuts.json</c> manifest against local targets under <see cref="LockDomain.Launcher"/>,
/// pruning only orphaned <see cref="ShortcutOwner.ScoopManaged"/> entries whose targets are confirmed missing while
/// preserving all <see cref="ShortcutOwner.UserCustom"/> entries, inaccessible targets, and unmanaged files in <c>run/</c>.
/// </summary>
public sealed class ShortcutReconciler
{
    private readonly ICrossProcessLockManager _lockManager;
    private readonly ShortcutCatalogService _catalogService;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="ShortcutReconciler"/>.
    /// </summary>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Launcher"/>.</param>
    /// <param name="catalogService">Managed shortcut catalog service.</param>
    /// <param name="auditLogWriter">Optional operational audit writer.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public ShortcutReconciler(
        ICrossProcessLockManager lockManager,
        ShortcutCatalogService catalogService,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentNullException.ThrowIfNull(catalogService);

        _lockManager = lockManager;
        _catalogService = catalogService;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Removes <see cref="ShortcutOwner.ScoopManaged"/> entries whose underlying targets are confirmed missing,
    /// staging shortcut file deletion prior to committing <c>shortcuts.json</c> so locked files never leave
    /// orphaned disk shortcuts behind, while leaving <see cref="ShortcutOwner.UserCustom"/> entries and
    /// unmanaged manual files untouched.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Reconciliation summary detailing removed, preserved broken user, and healthy entries.</returns>
    public async ValueTask<WinRackResult<ShortcutReconcileResult>> ReconcileAsync(
        CancellationToken cancellationToken = default)
    {
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.reconcile",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ShortcutReconcileResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            var docResult = await _catalogService.LoadCatalogForMutationUnlockedAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!docResult.TryGetSuccess(out var document))
            {
                docResult.TryGetFailure(out var docFailure);
                return WinRackResult.Fail<ShortcutReconcileResult>(
                    docFailure.Code,
                    docFailure.Detail,
                    docFailure.Parameters);
            }

            List<ShortcutEntry> removedAbsentScoop = [];
            List<(ShortcutEntry Entry, string Path)> candidateExistingScoop = [];
            List<ShortcutEntry> keptEntries = [];
            List<ShortcutDiagnosticItem> preservedBrokenUser = [];
            List<ShortcutDiagnosticItem> preservedManagedDiscrepancies = [];
            var healthyCount = 0;

            foreach (var entry in document.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var diagnostic = _catalogService.InspectEntryHealth(entry);
                if (entry.Owner == ShortcutOwner.ScoopManaged &&
                    diagnostic.Status == ShortcutHealthStatus.TargetMissing)
                {
                    if (!_catalogService.TryGetContainedShortcutFilePath(entry.Alias, entry.Kind, out var containedPath))
                    {
                        return WinRackResult.Fail<ShortcutReconcileResult>(
                            WinRackErrorCode.InvalidAlias,
                            "Derived shortcut path escaped WinRack run directory.");
                    }

                    if (!File.Exists(containedPath))
                    {
                        // Target and shortcut file are both already absent; prune manifest without staging/deleting any new file at containedPath.
                        removedAbsentScoop.Add(entry);
                    }
                    else
                    {
                        candidateExistingScoop.Add((entry, containedPath));
                    }

                    continue;
                }

                keptEntries.Add(entry);
                if (diagnostic.Status == ShortcutHealthStatus.Healthy)
                {
                    healthyCount++;
                }
                else if (entry.Owner == ShortcutOwner.UserCustom)
                {
                    preservedBrokenUser.Add(diagnostic);
                }
            }

            List<ShortcutEntry> removedScoop = [.. removedAbsentScoop];
            List<(string Original, string Staged)> confirmedStagedFiles = [];

            if (candidateExistingScoop.Count > 0)
            {
                var candidatePaths = candidateExistingScoop.Select(static c => c.Path).ToArray();
                var stageResult = _catalogService.TryStageFilesForDeletion(candidatePaths, out var stagedAll);
                if (stageResult.TryGetFailure(out var stageFailure))
                {
                    return WinRackResult.Fail<ShortcutReconcileResult>(
                        stageFailure.Code,
                        stageFailure.Detail,
                        stageFailure.Parameters);
                }

                var stagedByOriginal = stagedAll.ToDictionary(static s => s.Original, static s => s.Staged, StringComparer.OrdinalIgnoreCase);
                foreach (var (entry, path) in candidateExistingScoop)
                {
                    if (!stagedByOriginal.TryGetValue(path, out var stagedPath))
                    {
                        removedScoop.Add(entry);
                        continue;
                    }

                    var matchStatus = ShortcutCatalogService.InspectStagedFileMatch(
                        entry,
                        stagedPath,
                        out var actualTarget,
                        out var readError);

                    if (matchStatus == ShortcutCatalogService.ShortcutFileMatchStatus.Matches)
                    {
                        removedScoop.Add(entry);
                        confirmedStagedFiles.Add((path, stagedPath));
                    }
                    else
                    {
                        _ = ShortcutCatalogService.TryRestoreSingleStagedFile((path, stagedPath));
                        keptEntries.Add(entry);
                        if (matchStatus == ShortcutCatalogService.ShortcutFileMatchStatus.Unreadable)
                        {
                            preservedManagedDiscrepancies.Add(new ShortcutDiagnosticItem(
                                entry,
                                ShortcutHealthStatus.ShortcutFileMissing,
                                path,
                                Detail: readError ?? $"Shortcut file '{path}' could not be read and was preserved."));
                        }
                        else
                        {
                            preservedManagedDiscrepancies.Add(new ShortcutDiagnosticItem(
                                entry,
                                ShortcutHealthStatus.TargetMismatch,
                                path,
                                ActualFileTarget: actualTarget,
                                Detail: $"Existing shortcut file '{path}' does not match missing Scoop-managed target '{entry.TargetPath}' and was preserved."));
                        }
                    }
                }

                if (confirmedStagedFiles.Count != stagedAll.Count)
                {
                    _catalogService.WriteStagedDeletesTracker(confirmedStagedFiles);
                }
            }

            if (removedScoop.Count > 0)
            {
                WinRackResult saveResult;
                try
                {
                    saveResult = await _catalogService.SaveDocumentUnlockedAsync(
                        document with { Items = keptEntries },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _catalogService.RestoreStagedFiles(confirmedStagedFiles);
                    throw;
                }

                if (saveResult.TryGetFailure(out var saveFailure))
                {
                    _catalogService.RestoreStagedFiles(confirmedStagedFiles);
                    return WinRackResult.Fail<ShortcutReconcileResult>(
                        saveFailure.Code,
                        saveFailure.Detail,
                        saveFailure.Parameters);
                }

                _catalogService.CleanupStagedFiles(confirmedStagedFiles);
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.reconcile",
                $"removed:{removedScoop.Count},preservedUserBroken:{preservedBrokenUser.Count}",
                AuditOutcome.Success,
                WinRackErrorCode.None).ConfigureAwait(false);

            return WinRackResult.Ok(new ShortcutReconcileResult(
                removedScoop,
                preservedBrokenUser,
                healthyCount,
                preservedManagedDiscrepancies));
        }
    }
}
