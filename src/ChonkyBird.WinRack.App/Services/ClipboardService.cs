using System.Runtime.InteropServices;
using ChonkyBird.WinRack.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Copies redacted plain text to the Windows system clipboard on the UI dispatcher thread.
/// </summary>
public sealed class ClipboardService : IClipboardService
{
    private readonly IUiDispatcher _uiDispatcher;

    /// <summary>
    /// Initializes a new <see cref="ClipboardService"/>.
    /// </summary>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public ClipboardService(IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        _uiDispatcher = uiDispatcher;
    }

    /// <inheritdoc />
    public void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        _ = _uiDispatcher.EnqueueAsync(() =>
        {
            try
            {
                var package = new DataPackage();
                package.SetText(text);
                Clipboard.SetContent(package);
                Clipboard.Flush();
            }
            catch (COMException)
            {
                // Ignore transient clipboard lock contention caused by external clipboard viewers.
            }
        });
    }
}
