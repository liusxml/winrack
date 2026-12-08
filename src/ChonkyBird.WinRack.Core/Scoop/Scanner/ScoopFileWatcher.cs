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
        => HandleRawFilesystemNotification(e.FullPath);

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
        => HandleRawFilesystemNotification(e.FullPath);

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        string? rootPath;
        lock (_sync)
        {
            if (_disposed || _watcher is null || _watchedRoot is null)
            {
                return;
            }

            rootPath = _watchedRoot;
        }

        // Internal buffer overflow or error drops individual paths; emit a root-level invalidation so callers rescan.
        QueueExternalNotification(rootPath);
    }

    private void HandleRawFilesystemNotification(string fullPath)
        => QueueExternalNotification(fullPath);

    private void QueueExternalNotification(string fullPath)
    {
        if (Volatile.Read(ref _suppressionCount) > 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _watcher is null)
            {
                return;
            }

            _pendingPath = fullPath;
            _hasPendingExternalChange = true;
            ArmDebounceTimerLocked();
        }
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
