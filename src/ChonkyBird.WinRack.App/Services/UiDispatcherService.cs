using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.UI.Dispatching;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Marshals Presentation updates onto WinUI 3's <see cref="DispatcherQueue"/>.
/// </summary>
public sealed class UiDispatcherService : IUiDispatcher
{
    private DispatcherQueue? _dispatcherQueue;

    /// <summary>
    /// Attaches the UI thread <see cref="DispatcherQueue"/> for the running shell window.
    /// </summary>
    /// <param name="dispatcherQueue">WinUI UI thread dispatcher queue.</param>
    public void Attach(DispatcherQueue dispatcherQueue)
    {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        _dispatcherQueue = dispatcherQueue;
    }

    /// <inheritdoc />
    public Task EnqueueAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var queue = _dispatcherQueue ?? throw new InvalidOperationException("UI dispatcher queue has not been attached.");
        if (queue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("The WinUI DispatcherQueue rejected the work item because the UI thread is shutting down."));
        }

        return tcs.Task;
    }

    /// <inheritdoc />
    public Task<T> EnqueueAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);

        var queue = _dispatcherQueue ?? throw new InvalidOperationException("UI dispatcher queue has not been attached.");
        if (queue.HasThreadAccess)
        {
            return Task.FromResult(func());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("The WinUI DispatcherQueue rejected the work item because the UI thread is shutting down."));
        }

        return tcs.Task;
    }
}
