namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Writes redacted per-role audit entries and queries merged cross-role audit history.
/// </summary>
public interface IAuditLogWriter
{
    /// <summary>
    /// Appends a single redacted audit entry to the current role's monthly JSONL shard.
    /// </summary>
    /// <param name="entry">The audit entry to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    Task WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and merges audit entries across all role shards in descending timestamp order.
    /// </summary>
    /// <param name="limit">Optional maximum number of entries to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Merged audit entries ordered newest first.</returns>
    Task<IReadOnlyList<AuditLogEntry>> ReadMergedAsync(int? limit = null, CancellationToken cancellationToken = default);
}
