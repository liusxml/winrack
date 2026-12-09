namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Abstracts native OS folder selection and file-save pickers.
/// </summary>
public interface IFilePickerService
{
    /// <summary>
    /// Prompts the user to select a local folder.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Selected local folder path, or <see langword="null"/> if cancelled.</returns>
    Task<string?> PickFolderAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user for a local file path.
    /// </summary>
    /// <param name="fileTypeFilters">Optional dot-prefixed file extensions (for example <c>.exe</c> or <c>.lnk</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Selected file path, or <see langword="null"/> if cancelled.</returns>
    Task<string?> PickFileAsync(
        IReadOnlyList<string>? fileTypeFilters = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user for a destination save file path.
    /// </summary>
    /// <param name="suggestedFileName">Default suggested file name without path.</param>
    /// <param name="fileTypeLabel">Human-readable filter description.</param>
    /// <param name="extension">File extension including leading dot (for example <c>.zip</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Selected destination path, or <see langword="null"/> if cancelled.</returns>
    Task<string?> PickSaveFileAsync(
        string suggestedFileName,
        string fileTypeLabel,
        string extension,
        CancellationToken cancellationToken = default);
}
