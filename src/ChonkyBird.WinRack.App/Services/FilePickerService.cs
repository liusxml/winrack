using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinUIEx;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Invokes native Windows folder and save-file pickers bound cleanly to the host window HWND.
/// </summary>
public sealed class FilePickerService : IFilePickerService
{
    private readonly IUiDispatcher _uiDispatcher;
    private Window? _hostWindow;

    /// <summary>
    /// Initializes a new <see cref="FilePickerService"/>.
    /// </summary>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public FilePickerService(IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        _uiDispatcher = uiDispatcher;
    }

    /// <summary>
    /// Attaches the desktop host window required to initialize HWND-owned WinUI file pickers.
    /// </summary>
    /// <param name="window">Host desktop window.</param>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _hostWindow = window;
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = _hostWindow ?? throw new InvalidOperationException("File picker host window has not been attached.");

        var pickOperation = await _uiDispatcher.EnqueueAsync(() =>
        {
            var picker = window.CreateFolderPicker();
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
            picker.FileTypeFilter.Add("*");
            return picker.PickSingleFolderAsync().AsTask(cancellationToken);
        }).ConfigureAwait(false);

        var folder = await pickOperation.ConfigureAwait(false);
        return folder?.Path;
    }

    /// <inheritdoc />
    public async Task<string?> PickFileAsync(
        IReadOnlyList<string>? fileTypeFilters = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = _hostWindow ?? throw new InvalidOperationException("File picker host window has not been attached.");

        var pickOperation = await _uiDispatcher.EnqueueAsync(() =>
        {
            var picker = window.CreateOpenFilePicker();
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
            if (fileTypeFilters is { Count: > 0 })
            {
                foreach (var filter in fileTypeFilters)
                {
                    if (string.IsNullOrWhiteSpace(filter))
                    {
                        continue;
                    }

                    var trimmed = filter.Trim();
                    picker.FileTypeFilter.Add(trimmed.StartsWith('.') ? trimmed : $".{trimmed}");
                }
            }

            if (picker.FileTypeFilter.Count == 0)
            {
                picker.FileTypeFilter.Add("*");
            }

            return picker.PickSingleFileAsync().AsTask(cancellationToken);
        }).ConfigureAwait(false);

        var file = await pickOperation.ConfigureAwait(false);
        return file?.Path;
    }

    /// <inheritdoc />
    public async Task<string?> PickSaveFileAsync(
        string suggestedFileName,
        string fileTypeLabel,
        string extension,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suggestedFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileTypeLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        cancellationToken.ThrowIfCancellationRequested();

        var window = _hostWindow ?? throw new InvalidOperationException("File picker host window has not been attached.");
        var normalizedExt = extension.StartsWith('.') ? extension : $".{extension}";

        var saveOperation = await _uiDispatcher.EnqueueAsync(() =>
        {
            var picker = window.CreateSaveFilePicker();
            picker.SuggestedStartLocation = PickerLocationId.Downloads;
            picker.SuggestedFileName = suggestedFileName;
            picker.FileTypeChoices.Add(fileTypeLabel, [normalizedExt]);
            return picker.PickSaveFileAsync().AsTask(cancellationToken);
        }).ConfigureAwait(false);

        var file = await saveOperation.ConfigureAwait(false);
        return file?.Path;
    }
}
