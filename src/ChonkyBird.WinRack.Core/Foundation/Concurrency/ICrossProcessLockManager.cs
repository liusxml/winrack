using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Concurrency;

/// <summary>
/// Represents one or more acquired cross-process domain locks that release automatically on disposal.
/// </summary>
public interface ICrossProcessLockLease : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Gets the deduplicated lock domains held by this lease in canonical acquisition order.
    /// </summary>
    IReadOnlyList<LockDomain> Domains { get; }

    /// <summary>
    /// Gets the lease metadata written to the acquired lock files.
    /// For composite leases, <see cref="LockLeaseInfo.AcquiredAtUtc"/> reflects completion of lock acquisition.
    /// </summary>
    LockLeaseInfo LeaseInfo { get; }
}

/// <summary>
/// Coordinates intra-process and cross-process domain locks in canonical lock order.
/// </summary>
public interface ICrossProcessLockManager
{
    /// <summary>
    /// Gets the WinRack process role represented by this lock manager instance.
    /// </summary>
    ProcessRole ProcessRole { get; }

    /// <summary>
    /// Acquires a single domain lock asynchronously.
    /// </summary>
    /// <param name="domain">The target domain to lock.</param>
    /// <param name="operation">A concise non-empty label describing the guarded operation.</param>
    /// <param name="timeout">Optional override for lock wait timeout; defaults by <see cref="ProcessRole"/>.</param>
    /// <param name="cancellationToken">Token used to cancel waiting for lock acquisition.</param>
    /// <returns>
    /// A <see cref="WinRackResult{T}"/> containing the active lease or <see cref="WinRackErrorCode.LockBusy"/>.
    /// </returns>
    ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireAsync(
        LockDomain domain,
        string operation,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acquires one or more domain locks atomically in canonical <c>Settings -&gt; Scoop -&gt; Vfox -&gt; Launcher</c> order.
    /// </summary>
    /// <param name="domains">The domains to lock.</param>
    /// <param name="operation">A concise non-empty label describing the guarded operation.</param>
    /// <param name="timeout">Optional override for total wait timeout across all domains.</param>
    /// <param name="cancellationToken">Token used to cancel waiting for lock acquisition.</param>
    /// <returns>
    /// A <see cref="WinRackResult{T}"/> containing the composite lease or <see cref="WinRackErrorCode.LockBusy"/>.
    /// </returns>
    ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireManyAsync(
        IEnumerable<LockDomain> domains,
        string operation,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs a best-effort non-blocking read of the current lease metadata stored in a domain lock file.
    /// </summary>
    /// <param name="domain">The domain whose lock file should be inspected.</param>
    /// <returns>The parsed <see cref="LockLeaseInfo"/> if readable and valid; otherwise, <see langword="null"/>.</returns>
    LockLeaseInfo? TryReadLease(LockDomain domain);
}
