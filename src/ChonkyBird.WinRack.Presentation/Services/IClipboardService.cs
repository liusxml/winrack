namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Copies plain text cleanly to the system clipboard.
/// </summary>
public interface IClipboardService
{
    /// <summary>
    /// Places <paramref name="text"/> onto the clipboard.
    /// </summary>
    /// <param name="text">Plain text payload.</param>
    void SetText(string text);
}
