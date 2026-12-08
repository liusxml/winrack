namespace ChonkyBird.WinRack.Presentation.Services;

internal static class UiDispatcherExtensions
{
    public static async Task TryEnqueueIgnoringShutdownAsync(this IUiDispatcher dispatcher, Action action)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            await dispatcher.EnqueueAsync(action).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Ignore UI dispatcher rejection when the desktop window is shutting down.
        }
    }
}
