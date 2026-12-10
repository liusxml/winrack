using ChonkyBird.WinRack.App.Views.Windows;
using ChonkyBird.WinRack.Presentation.Services;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Host WinUI bridge forwarding Presentation lifetime requests (such as P2 detached self-update graceful exit)
/// directly to the active <see cref="MainWindow"/>.
/// </summary>
public sealed class AppLifetimeService : IAppLifetimeService
{
    private MainWindow? _mainWindow;

    /// <summary>
    /// Attaches the active primary desktop shell window.
    /// </summary>
    /// <param name="window">Active main window instance.</param>
    public void Attach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _mainWindow = window;
    }

    /// <inheritdoc />
    public void RequestGracefulExitForSelfUpdate()
        => _mainWindow?.RequestGracefulExitForSelfUpdate();
}
