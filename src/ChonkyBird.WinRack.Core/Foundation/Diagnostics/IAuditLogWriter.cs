using ChonkyBird.WinRack.Core.Foundation.Errors;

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
    /// <returns>A <see cref="WinRackResult"/> indicating write success or structured failure.</returns>
    Task<WinRackResult> WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and merges audit entries across all role shards in descending timestamp order.
    /// </summary>
    /// <param name="limit">Optional maximum number of entries to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="WinRackResult{T}"/> containing merged audit entries ordered newest first.</returns>
    Task<WinRackResult<IReadOnlyList<AuditLogEntry>>> ReadMergedAsync(int? limit = null, CancellationToken cancellationToken = default);
}
