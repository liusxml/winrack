using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Invokes native Windows App SDK 2.7 file and folder pickers bound directly to the host window's
/// <see cref="Microsoft.UI.WindowId"/> without legacy <c>IInitializeWithWindow</c> interop.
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
    /// Attaches the desktop host window required to bind pickers to <see cref="Microsoft.UI.Windowing.AppWindow.Id"/>.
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
            var picker = new FolderPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
            };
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
            var picker = new FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
            };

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
            var picker = new FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                SuggestedFileName = suggestedFileName,
                DefaultFileExtension = normalizedExt,
            };
            picker.FileTypeChoices.Add(fileTypeLabel, [normalizedExt]);
            return picker.PickSaveFileAsync().AsTask(cancellationToken);
        }).ConfigureAwait(false);

        var file = await saveOperation.ConfigureAwait(false);
        return file?.Path;
    }
}
