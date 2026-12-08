using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Coordinates generational updates to <see cref="ScoopFileWatcher"/> so delayed startup scans
/// cannot overwrite newer root selections made in Settings.
/// </summary>
public sealed class ScoopWatcherController
{
    private readonly ScoopFileWatcher _watcher;
    private readonly Lock _sync = new();
    private long _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScoopWatcherController"/> class.
    /// </summary>
    /// <param name="watcher">Underlying foreground Scoop directory watcher.</param>
    public ScoopWatcherController(ScoopFileWatcher watcher)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        _watcher = watcher;
    }

    /// <summary>
    /// Captures the current watcher configuration generation token prior to asynchronous path resolution.
    /// </summary>
    /// <returns>Monotonic configuration generation value.</returns>
    public long CaptureGeneration()
    {
        lock (_sync)
        {
            return _generation;
        }
    }

    /// <summary>
    /// Starts or stops the Scoop watcher for <paramref name="userRoot"/> unless a newer generation
    /// has superseded <paramref name="expectedGeneration"/>.
    /// </summary>
    /// <param name="userRoot">Resolved local Scoop root directory, or <see langword="null"/> to stop watching.</param>
    /// <param name="expectedGeneration">Optional generation captured before asynchronous resolution.</param>
    public void ApplyRoot(string? userRoot, long? expectedGeneration = null)
    {
        lock (_sync)
        {
            if (expectedGeneration.HasValue && _generation != expectedGeneration.Value)
            {
                return;
            }

            _generation++;
            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                _watcher.Start(userRoot);
            }
            else
            {
                _watcher.Stop();
            }
        }
    }

    /// <summary>
    /// Stops monitoring and advances the generation token to reject any in-flight startup assignments.
    /// </summary>
    public void Stop()
    {
        lock (_sync)
        {
            _generation++;
            _watcher.Stop();
        }
    }
}
