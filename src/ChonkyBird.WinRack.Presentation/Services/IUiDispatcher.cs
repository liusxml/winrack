namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Marshals state updates cleanly onto the active UI thread or dispatcher queue.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>
    /// Enqueues an asynchronous action onto the UI thread.
    /// </summary>
    /// <param name="action">Work item modifying UI-bound state.</param>
    /// <returns>Task completing after <paramref name="action"/> finishes executing.</returns>
    Task EnqueueAsync(Action action);

    /// <summary>
    /// Enqueues an asynchronous function onto the UI thread and returns its result.
    /// </summary>
    /// <typeparam name="T">Return value type.</typeparam>
    /// <param name="func">Function computing a result on the UI thread.</param>
    /// <returns>Task producing the computed value.</returns>
    Task<T> EnqueueAsync<T>(Func<T> func);
}
