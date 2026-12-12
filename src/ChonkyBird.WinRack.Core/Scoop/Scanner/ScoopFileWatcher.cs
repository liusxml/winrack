using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Event payload emitted by <see cref="ScoopFileWatcher"/> when external Scoop filesystem mutations settle.
/// </summary>
/// <param name="changedPath">Last observed modified file or directory path.</param>
/// <param name="observedAtUtc">UTC timestamp when the debounced notification fired.</param>
public sealed class ScoopExternalChangeEventArgs(string changedPath, DateTimeOffset observedAtUtc) : EventArgs
{
    /// <summary>
    /// Gets the last observed modified path.
    /// </summary>
    public string ChangedPath { get; } = changedPath;

    /// <summary>
    /// Gets the UTC timestamp when the debounced notification fired.
    /// </summary>
    public DateTimeOffset ObservedAtUtc { get; } = observedAtUtc;
}

/// <summary>
/// Watches a Scoop root directory while the interactive desktop window is open,
/// with reference-counted write self-suppression so WinRack's own mutations never cause spurious refreshes.
/// </summary>
public sealed class ScoopFileWatcher : IDisposable
{
    private static readonly char[] PathSeparators =
    [
        Path.DirectorySeparatorChar,
        Path.AltDirectorySeparatorChar,
    ];

    private static readonly FrozenSet<string> ScoopMetadataFileNames = FrozenSet.ToFrozenSet(
        [
            "manifest.json",
            "scoop-manifest.json",
            "install.json",
            "scoop-install.json",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly TimeSpan _debounceWindow;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _sync = new();

    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _watchedRoot;
    private string _pendingPath = string.Empty;
    private bool _hasPendingExternalChange;
    private long _watchSessionId;
    private long _debounceGeneration;
    private int _suppressionCount;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="ScoopFileWatcher"/> in an inactive state (never auto-starts).
    /// </summary>
    /// <param name="debounceWindow">Optional debounce delay before emitting change notifications; defaults to 250 ms.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public ScoopFileWatcher(TimeSpan? debounceWindow = null, TimeProvider? timeProvider = null)
    {
        var effectiveDebounce = debounceWindow ?? TimeSpan.FromMilliseconds(250);
        ArgumentOutOfRangeException.ThrowIfLessThan(effectiveDebounce, TimeSpan.Zero);

        _debounceWindow = effectiveDebounce;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Raised after external non-suppressed Scoop filesystem changes settle past the debounce window.
    /// </summary>
    public event EventHandler<ScoopExternalChangeEventArgs>? ExternalChangeDetected;

    /// <summary>
    /// Gets a value indicating whether an active watcher is currently monitoring disk changes.
    /// </summary>
    public bool IsWatching
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _watcher is not null && _watcher.EnableRaisingEvents;
            }
        }
    }

    /// <summary>
    /// Begins monitoring <paramref name="scoopUserRoot"/> when it is a safe existing local directory.
    /// </summary>
    /// <param name="scoopUserRoot">Local Scoop root directory.</param>
    public void Start(string scoopUserRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!LocalPathGuard.TryNormalizeLocalPath(scoopUserRoot, out var safeRoot) ||
            !Directory.Exists(safeRoot))
        {
            Stop();
            return;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (string.Equals(_watchedRoot, safeRoot, StringComparison.OrdinalIgnoreCase) &&
                _watcher is { EnableRaisingEvents: true })
            {
                return;
            }

            StopInternal();

            var watcher = new FileSystemWatcher(safeRoot)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite,
            };

            watcher.Changed += OnFileSystemEvent;
            watcher.Created += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
            _watchedRoot = safeRoot;
        }
    }

    /// <summary>
    /// Enters a reference-counted write-suppression scope so WinRack's own Scoop mutations
    /// do not trigger <see cref="ExternalChangeDetected"/>.
    /// </summary>
    /// <returns>An <see cref="IDisposable"/> scope that restores monitoring when disposed.</returns>
    public IDisposable EnterWriteSuppression()
    {
        Interlocked.Increment(ref _suppressionCount);
        return new SuppressionScope(this);
    }

    /// <summary>
    /// Stops watching and immediately releases underlying OS filesystem and timer handles.
    /// </summary>
    public void Stop()
    {
        lock (_sync)
        {
            StopInternal();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopInternal();
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        => QueueExternalNotification(sender, e.FullPath, e.ChangeType, useWatchedRoot: false);

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
        => QueueExternalNotification(sender, e.FullPath, e.ChangeType, useWatchedRoot: false);

    private void OnWatcherError(object sender, ErrorEventArgs e)
        => QueueExternalNotification(sender, fullPath: null, WatcherChangeTypes.All, useWatchedRoot: true);

    private void QueueExternalNotification(
        object sender,
        string? fullPath,
        WatcherChangeTypes changeType,
        bool useWatchedRoot)
    {
        if (Volatile.Read(ref _suppressionCount) > 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _watcher is null || !ReferenceEquals(sender, _watcher))
            {
                return;
            }

            var targetPath = useWatchedRoot ? _watchedRoot : fullPath;
            if (string.IsNullOrEmpty(targetPath))
            {
                return;
            }

            if (!useWatchedRoot &&
                _watchedRoot is not null &&
                !IsRelevantScoopPath(_watchedRoot, targetPath, changeType))
            {
                return;
            }

            _pendingPath = targetPath;
            _hasPendingExternalChange = true;
            ArmDebounceTimerLocked();
        }
    }

    internal static bool IsRelevantScoopPath(
        string watchedRoot,
        string fullPath,
        WatcherChangeTypes changeType = WatcherChangeTypes.Created)
    {
        if (string.IsNullOrWhiteSpace(watchedRoot) || string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        string relative;
        try
        {
            relative = Path.GetRelativePath(watchedRoot, fullPath);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(relative) ||
            string.Equals(relative, ".", StringComparison.Ordinal) ||
            relative.StartsWith("..", StringComparison.Ordinal))
        {
            return false;
        }

        var isModifyOnly = changeType == WatcherChangeTypes.Changed;
        var segments = relative.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length <= 1)
        {
            // Ignore directory LastWrite churn on top-level Scoop folders (apps/persist/cache/buckets/shims).
            return !isModifyOnly;
        }

        var top = segments[0];
        if (string.Equals(top, "apps", StringComparison.OrdinalIgnoreCase))
        {
            // Ignore Changed (LastWrite) events on apps/<app> and apps/<app>/<version|current>, which NTFS
            // emits whenever a running portable Scoop app (e.g. MobaXterm/Rider) writes INI/backup/log files
            // directly inside its version folder. Keep structural Created/Deleted/Renamed events and real
            // Scoop metadata file updates.
            if (segments.Length <= 3)
            {
                return !isModifyOnly;
            }

            return segments.Length == 4 && ScoopMetadataFileNames.Contains(segments[3]);
        }

        if (string.Equals(top, "persist", StringComparison.OrdinalIgnoreCase))
        {
            // Only observe top-level persist/<app> creation/removal/rename; ignore LastWrite churn on persist/<app>
            // and nested files written by running apps.
            return !isModifyOnly && segments.Length == 2;
        }

        if (string.Equals(top, "buckets", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 3 || !isModifyOnly;
        }

        if (string.Equals(top, "shims", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length == 2;
        }

        if (string.Equals(top, "cache", StringComparison.OrdinalIgnoreCase))
        {
            // React to completed/removed cache archives without firing on every download chunk write.
            return !isModifyOnly && segments.Length == 2;
        }

        return false;
    }

    private void ArmDebounceTimerLocked()
    {
        _debounceGeneration++;
        var token = new DebounceToken(_watchSessionId, _debounceGeneration);
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(OnDebounceElapsed, token, _debounceWindow, Timeout.InfiniteTimeSpan);
    }

    private void OnDebounceElapsed(object? state)
    {
        if (state is not DebounceToken token)
        {
            return;
        }

        string pathToReport;
        lock (_sync)
        {
            if (_disposed ||
                _watcher is null ||
                token.SessionId != _watchSessionId ||
                token.Generation != _debounceGeneration ||
                !_hasPendingExternalChange)
            {
                return;
            }

            // Preserve the accepted external change while suppression is active; ExitSuppression will rearm it.
            if (Volatile.Read(ref _suppressionCount) > 0)
            {
                return;
            }

            pathToReport = _pendingPath;
            _hasPendingExternalChange = false;
            _pendingPath = string.Empty;
        }

        ExternalChangeDetected?.Invoke(this, new ScoopExternalChangeEventArgs(pathToReport, _timeProvider.GetUtcNow()));
    }

    private void ExitSuppression()
    {
        if (Interlocked.Decrement(ref _suppressionCount) != 0)
        {
            return;
        }

        lock (_sync)
        {
            if (!_disposed && _watcher is not null && _hasPendingExternalChange)
            {
                ArmDebounceTimerLocked();
            }
        }
    }

    private void StopInternal()
    {
        _watchSessionId++;
        _debounceGeneration++;
        _hasPendingExternalChange = false;

        if (_debounceTimer is not null)
        {
            _debounceTimer.Dispose();
            _debounceTimer = null;
        }

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFileSystemEvent;
            _watcher.Created -= OnFileSystemEvent;
            _watcher.Deleted -= OnFileSystemEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }

        _watchedRoot = null;
        _pendingPath = string.Empty;
    }

    private sealed record DebounceToken(long SessionId, long Generation);

    private sealed class SuppressionScope(ScoopFileWatcher owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ExitSuppression();
            }
        }
    }
}
