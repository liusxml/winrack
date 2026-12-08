using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.UI.Xaml;
using WinUIEx;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Applies WinRack's bundled multi-resolution icon asset to desktop windows after validating local drive paths.
/// </summary>
public static class AppIconService
{
    /// <summary>
    /// Sets the window taskbar and title-bar icon to <c>Assets\WinRack.ico</c> when available.
    /// </summary>
    /// <param name="window">Target WinUI <see cref="Window"/>.</param>
    public static void ApplyWindowIcon(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var candidate = Path.Combine(AppContext.BaseDirectory, "Assets", "WinRack.ico");
        if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var safeIconPath) && File.Exists(safeIconPath))
        {
            window.SetIcon(safeIconPath);
        }
    }
}
