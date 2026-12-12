using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Asynchronous, bounded-memory cache extracting native Windows Shell icons (BGRA32 pixel payloads)
/// off the UI thread via <see cref="Win32ShellIconExtractor"/> after enforcing local drive-rooted path safety.
/// </summary>
public sealed class NativeShellIconService : IDisposable
{
    private const int MaxCacheEntries = 160;
    private const int MaxConcurrentExtractions = 4;

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, ExtractedIcon?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _insertionOrder = new();
    private readonly SemaphoreSlim _extractionGate = new(MaxConcurrentExtractions, MaxConcurrentExtractions);
    private int _disposed;

    /// <summary>
    /// Asynchronously retrieves a cached or freshly extracted BGRA32 Shell icon for a validated local file or directory.
    /// </summary>
    /// <param name="filePath">Candidate local executable, shortcut (<c>.lnk</c>), or directory path.</param>
    /// <param name="cancellationToken">Cancellation token aborting queued work when UI items recycle or unload.</param>
    /// <returns>Extracted BGRA32 icon payload, or <see langword="null"/> when invalid, unsafe, or unavailable.</returns>
    public async Task<ExtractedIcon?> GetIconAsync(string? filePath, CancellationToken cancellationToken = default)
    {
        if (IsDisposed ||
            string.IsNullOrWhiteSpace(filePath) ||
            !LocalPathGuard.TryNormalizeLocalPath(filePath, out var safePath))
        {
            return null;
        }

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(safePath, out var cached))
            {
                return cached;
            }
        }

        var acquired = false;
        try
        {
            await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (IsDisposed)
            {
                return null;
            }

            lock (_cacheLock)
            {
                if (_cache.TryGetValue(safePath, out var cachedAfterWait))
                {
                    return cachedAfterWait;
                }
            }

            var extracted = await Task.Run(
                () => Win32ShellIconExtractor.TryExtractIcon(safePath, smallIcon: false),
                cancellationToken).ConfigureAwait(false);

            StoreCacheEntry(safePath, extracted);
            return extracted;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            if (acquired && !IsDisposed)
            {
                try
                {
                    _extractionGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Service disposed while background extraction unwound.
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_cacheLock)
        {
            _cache.Clear();
            _insertionOrder.Clear();
        }

        _extractionGate.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private void StoreCacheEntry(string normalizedPath, ExtractedIcon? icon)
    {
        lock (_cacheLock)
        {
            if (IsDisposed)
            {
                return;
            }

            if (_cache.ContainsKey(normalizedPath))
            {
                _cache[normalizedPath] = icon;
                return;
            }

            while (_cache.Count >= MaxCacheEntries && _insertionOrder.Count > 0)
            {
                var oldest = _insertionOrder.Dequeue();
                _cache.Remove(oldest);
            }

            _cache[normalizedPath] = icon;
            _insertionOrder.Enqueue(normalizedPath);
        }
    }
}
