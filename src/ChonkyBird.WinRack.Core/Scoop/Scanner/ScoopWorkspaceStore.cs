using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Provides thread-safe in-memory caching and snapshot notifications over <see cref="IScoopScanner"/>.
/// </summary>
public sealed class ScoopWorkspaceStore
{
    private readonly IScoopScanner _scanner;
    private readonly Lock _sync = new();
    private readonly Lock _notifyLock = new();
    private ScoopWorkspaceSnapshot? _currentSnapshot;
    private long _latestGeneration;
    private long _publishedGeneration;
    private long _notifiedGeneration;

    /// <summary>
    /// Initializes a new <see cref="ScoopWorkspaceStore"/>.
    /// </summary>
    /// <param name="scanner">Underlying Scoop workspace scanner.</param>
    public ScoopWorkspaceStore(IScoopScanner scanner)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        _scanner = scanner;
    }

    /// <summary>
    /// Raised after <see cref="RefreshAsync"/> finishes updating <see cref="CurrentSnapshot"/>.
    /// </summary>
    public event EventHandler<ScoopWorkspaceSnapshot>? WorkspaceUpdated;

    /// <summary>
    /// Gets the latest cached workspace snapshot, or <see langword="null"/> before first refresh.
    /// </summary>
    public ScoopWorkspaceSnapshot? CurrentSnapshot
        => Volatile.Read(ref _currentSnapshot);

    /// <summary>
    /// Rescans the Scoop workspace and updates <see cref="CurrentSnapshot"/>.
    /// </summary>
    /// <param name="settings">Optional WinRack settings containing <c>customScoopRoot</c>.</param>
    /// <param name="forceRefreshCatalog">Whether to force full catalog re-indexing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated <see cref="ScoopWorkspaceSnapshot"/>.</returns>
    public async Task<ScoopWorkspaceSnapshot> RefreshAsync(
        WinRackSettings? settings = null,
        bool forceRefreshCatalog = false,
        CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Increment(ref _latestGeneration);
        var snapshot = await _scanner.ScanWorkspaceAsync(settings, forceRefreshCatalog, cancellationToken)
            .ConfigureAwait(false);

        lock (_sync)
        {
            if (generation < _publishedGeneration && Volatile.Read(ref _currentSnapshot) is { } latest)
            {
                return latest;
            }

            _publishedGeneration = generation;
            Volatile.Write(ref _currentSnapshot, snapshot);
        }

        lock (_notifyLock)
        {
            if (generation < _notifiedGeneration)
            {
                return Volatile.Read(ref _currentSnapshot) ?? snapshot;
            }

            _notifiedGeneration = generation;
            WorkspaceUpdated?.Invoke(this, snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// Searches the cached catalog snapshot in memory without spawning external processes or disk scans.
    /// </summary>
    /// <param name="query">Optional search term.</param>
    /// <param name="bucketFilter">Optional bucket name filter.</param>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <returns>Matching catalog entries, or empty when no snapshot has been loaded yet.</returns>
    public IReadOnlyList<ScoopCatalogEntry> SearchCatalog(
        string? query,
        string? bucketFilter = null,
        int limit = 50)
    {
        var snapshot = CurrentSnapshot;
        if (snapshot is null)
        {
            return [];
        }

        return CatalogIndexStore.Search(snapshot.Catalog, query, bucketFilter, limit);
    }
}
