using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// GUI-only service that inspects, writes, and removes WinRack's fenced managed block inside the current user's
/// PowerShell <c>$PROFILE</c> with non-admin <c>CurrentUser</c> execution policy handling, external deduplication,
/// and pre-change <see cref="Foundation.Persistence.SnapshotTargetKind.TextFile"/> snapshots.
/// </summary>
public interface IManagedProfileWriter
{
    /// <summary>
    /// Inspects the resolved PowerShell <c>$PROFILE</c> path, fenced block presence, external duplicate hooks,
    /// and current execution policy status strictly read-only.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Current <see cref="ManagedProfileStatus"/> or structured failure.</returns>
    ValueTask<WinRackResult<ManagedProfileStatus>> InspectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly writes or updates WinRack's fenced managed block inside PowerShell <c>$PROFILE</c>, recording a
    /// <see cref="Foundation.Persistence.SnapshotTargetKind.TextFile"/> snapshot before modifying disk.
    /// </summary>
    /// <param name="selection">Selected terminal initialization components.</param>
    /// <param name="ensureExecutionPolicy">When <see langword="true"/>, checks and optionally sets non-admin <c>CurrentUser</c> <c>RemoteSigned</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed write result or structured failure.</returns>
    ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteManagedBlockAsync(
        ProfileSnippetSelection selection,
        bool ensureExecutionPolicy = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Partially updates a subset of components inside WinRack's PowerShell <c>$PROFILE</c> fenced block while
    /// preserving any untouched components owned by other domains (for example keeping <c>vfox</c> when editing
    /// terminal hooks, or keeping terminal hooks when toggling <c>vfox</c>).
    /// </summary>
    /// <param name="patch">Partial component overrides; <see langword="null"/> fields preserve existing managed state.</param>
    /// <param name="ensureExecutionPolicy">When <see langword="true"/>, checks and optionally sets non-admin <c>CurrentUser</c> <c>RemoteSigned</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed write/removal result or structured failure.</returns>
    ValueTask<WinRackResult<ManagedProfileWriteResult>> UpdateManagedComponentsAsync(
        ProfileSnippetPatch patch,
        bool ensureExecutionPolicy = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes only WinRack's fenced managed block from PowerShell <c>$PROFILE</c> while preserving all other user
    /// lines, recording a pre-change <see cref="Foundation.Persistence.SnapshotTargetKind.TextFile"/> snapshot first.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Removal outcome or structured failure.</returns>
    ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockAsync(
        CancellationToken cancellationToken = default);
}
