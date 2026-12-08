using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Delegates allowlisted <c>HKLM</c> registry rollback operations to an elevated UAC channel.
/// </summary>
public interface IHklmRegistryRollbackHandler
{
    /// <summary>
    /// Applies a single allowlisted <c>HKLM</c> registry rollback entry.
    /// </summary>
    /// <param name="entry">The registry snapshot entry to restore.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="WinRackResult"/> indicating completion or failure.</returns>
    ValueTask<WinRackResult> ApplyHklmRollbackAsync(
        ChangeSnapshotEntry entry,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Records pre-change configuration snapshots and supports conflict-checked rollback with FIFO retention.
/// </summary>
public interface IChangeJournal
{
    /// <summary>
    /// Persists a pre-change rollback snapshot and enforces FIFO retention limits.
    /// </summary>
    /// <param name="trigger">The domain trigger initiating the snapshot.</param>
    /// <param name="sourceSummary">Concise human-readable summary of the pending operation.</param>
    /// <param name="entries">Target resource states captured before mutation.</param>
    /// <param name="snapshotId">Optional validated snapshot identifier; generated if <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The persisted <see cref="ChangeSnapshot"/>.</returns>
    ValueTask<WinRackResult<ChangeSnapshot>> RecordSnapshotAsync(
        ChangeTrigger trigger,
        string sourceSummary,
        IReadOnlyList<ChangeSnapshotEntry> entries,
        string? snapshotId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Recomputes post-change SHA-256 hashes for an existing snapshot after its targets were mutated.
    /// </summary>
    /// <param name="snapshotId">Target snapshot identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated <see cref="ChangeSnapshot"/>.</returns>
    ValueTask<WinRackResult<ChangeSnapshot>> FinalizePostChangeStateAsync(
        string snapshotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists persisted snapshots ordered newest-first.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Ordered list of readable snapshots.</returns>
    ValueTask<WinRackResult<IReadOnlyList<ChangeSnapshot>>> ListSnapshotsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a single snapshot by identifier.
    /// </summary>
    /// <param name="snapshotId">Target snapshot identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The requested snapshot or a structured failure.</returns>
    ValueTask<WinRackResult<ChangeSnapshot>> GetSnapshotAsync(
        string snapshotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks current disk and registry state against expected post-change hashes to detect external drift.
    /// </summary>
    /// <param name="snapshotId">Target snapshot identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Any detected conflicts, or an empty list if targets match expected state.</returns>
    ValueTask<WinRackResult<IReadOnlyList<RollbackConflict>>> CheckRollbackConflictsAsync(
        string snapshotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores all targets recorded in <paramref name="snapshotId"/> in reverse order.
    /// </summary>
    /// <param name="snapshotId">Target snapshot identifier.</param>
    /// <param name="forceOnConflict">When <see langword="true"/>, proceeds even if external modifications were detected.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="WinRackResult"/> indicating rollback success or structured conflict/validation failure.</returns>
    ValueTask<WinRackResult> RollbackAsync(
        string snapshotId,
        bool forceOnConflict = false,
        CancellationToken cancellationToken = default);
}
