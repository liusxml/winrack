using Microsoft.UI.Dispatching;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Coalesces rapid background callbacks into bounded UI dispatcher batches (<c>50 ms</c> cadence)
/// to avoid UI message queue saturation during high-throughput command streaming.
/// </summary>
public sealed class LogBatchDispatcher : IDisposable
{
    private const int BatchIntervalMilliseconds = 50;
    private const int MaxBatchSize = 64;

    private readonly Lock _sync = new();
    private readonly Queue<Action> _pending = [];
    private readonly Timer _flushTimer;

    private DispatcherQueue? _dispatcherQueue;
    private bool _flushScheduled;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="LogBatchDispatcher"/>.
    /// </summary>
    public LogBatchDispatcher()
    {
        _flushTimer = new Timer(static state => ((LogBatchDispatcher)state!).RequestUiDrain(), this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Attaches the host UI <see cref="DispatcherQueue"/> used to drain buffered UI actions.
    /// </summary>
    /// <param name="dispatcherQueue">Target WinUI <see cref="DispatcherQueue"/>.</param>
    public void Attach(DispatcherQueue dispatcherQueue)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);

        lock (_sync)
        {
            _dispatcherQueue = dispatcherQueue;
        }
    }

    /// <summary>
    /// Enqueues a UI work item for coalesced execution on the attached dispatcher thread.
    /// </summary>
    /// <param name="action">Action to execute on the UI thread.</param>
    public void Enqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _pending.Enqueue(action);
            if (!_flushScheduled)
            {
                _flushScheduled = true;
                _flushTimer.Change(BatchIntervalMilliseconds, Timeout.Infinite);
            }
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
            _flushScheduled = false;
            _pending.Clear();
        }

        _flushTimer.Dispose();
    }

    private void RequestUiDrain()
    {
        DispatcherQueue? queue;
        lock (_sync)
        {
            if (_disposed || _pending.Count == 0)
            {
                _flushScheduled = false;
                return;
            }

            queue = _dispatcherQueue;
        }

        if (queue is null || !queue.TryEnqueue(DrainBatchOnUiThread))
        {
            lock (_sync)
            {
                _pending.Clear();
                _flushScheduled = false;
            }
        }
    }

    private void DrainBatchOnUiThread()
    {
        var batch = new List<Action>(MaxBatchSize);
        var hasMore = false;

        lock (_sync)
        {
            if (_disposed)
            {
                _pending.Clear();
                _flushScheduled = false;
                return;
            }

            while (batch.Count < MaxBatchSize && _pending.Count > 0)
            {
                batch.Add(_pending.Dequeue());
            }

            hasMore = _pending.Count > 0;
            _flushScheduled = hasMore;
            if (hasMore)
            {
                _flushTimer.Change(BatchIntervalMilliseconds, Timeout.Infinite);
            }
        }

        foreach (var item in batch)
        {
            item();
        }
    }
}
