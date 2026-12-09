using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;

namespace ChonkyBird.WinRack.Core.Launcher.Services;

/// <summary>
/// Reconciles WinRack's <c>shortcuts.json</c> manifest against local targets under <see cref="LockDomain.Launcher"/>,
/// pruning only orphaned <see cref="ShortcutOwner.ScoopManaged"/> entries while preserving all
/// <see cref="ShortcutOwner.UserCustom"/> entries and unmanaged files in <c>run/</c>.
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
    /// Removes <see cref="ShortcutOwner.ScoopManaged"/> entries whose underlying targets no longer exist,
    /// leaving <see cref="ShortcutOwner.UserCustom"/> entries and unmanaged manual files untouched.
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

            List<ShortcutEntry> removedScoop = [];
            List<ShortcutEntry> keptEntries = [];
            List<ShortcutDiagnosticItem> preservedBrokenUser = [];
            List<string> filesToDelete = [];
            var healthyCount = 0;

            foreach (var entry in document.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var diagnostic = _catalogService.InspectEntryHealth(entry);
                if (entry.Owner == ShortcutOwner.ScoopManaged &&
                    diagnostic.Status == ShortcutHealthStatus.TargetMissing)
                {
                    removedScoop.Add(entry);
                    filesToDelete.Add(diagnostic.ShortcutFilePath);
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

            if (removedScoop.Count > 0)
            {
                var saveResult = await _catalogService.SaveDocumentUnlockedAsync(
                    document with { Items = keptEntries },
                    cancellationToken).ConfigureAwait(false);
                if (saveResult.TryGetFailure(out var saveFailure))
                {
                    return WinRackResult.Fail<ShortcutReconcileResult>(
                        saveFailure.Code,
                        saveFailure.Detail,
                        saveFailure.Parameters);
                }

                foreach (var filePath in filesToDelete)
                {
                    TryDeleteSilent(filePath);
                }
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                "launcher.reconcile",
                $"removed:{removedScoop.Count},preservedUserBroken:{preservedBrokenUser.Count}",
                AuditOutcome.Success,
                WinRackErrorCode.None,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return WinRackResult.Ok(new ShortcutReconcileResult(
                removedScoop,
                preservedBrokenUser,
                healthyCount));
        }
    }

    private static void TryDeleteSilent(string filePath)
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
            // Best-effort deletion of orphaned managed shortcut file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort deletion of orphaned managed shortcut file.
        }
    }
}
