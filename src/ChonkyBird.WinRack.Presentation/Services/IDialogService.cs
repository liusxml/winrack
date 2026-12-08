namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Abstracts modal confirmations, folder prompts, and custom ViewModel-driven dialogs.
/// </summary>
public interface IDialogService
{
    /// <summary>
    /// Displays an explicit user confirmation prompt.
    /// </summary>
    /// <param name="title">Localized dialog title.</param>
    /// <param name="message">Localized confirmation body text.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> if confirmed; otherwise <see langword="false"/>.</returns>
    Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user to select a local folder path.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Selected local folder path, or <see langword="null"/> if cancelled.</returns>
    Task<string?> PickFolderAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Displays a custom dialog backed by <paramref name="dialogViewModel"/> and returns its typed result.
    /// </summary>
    /// <typeparam name="TResult">Expected dialog outcome type.</typeparam>
    /// <param name="dialogViewModel">Dialog ViewModel payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Dialog result, or <see langword="default"/> when dismissed.</returns>
    Task<TResult?> ShowCustomDialogAsync<TResult>(
        object dialogViewModel,
        CancellationToken cancellationToken = default);
}
