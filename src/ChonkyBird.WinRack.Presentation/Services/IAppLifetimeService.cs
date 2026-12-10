namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Abstracts desktop application host shutdown so Presentation ViewModels can request a clean,
/// lock-releasing window exit immediately after launching a P2 detached self-update process.
/// </summary>
public interface IAppLifetimeService
{
    /// <summary>
    /// Requests the host desktop window to stop file watchers, flush bounded placement state,
    /// release cross-process locks, and exit gracefully without prompting for active-task confirmation.
    /// </summary>
    void RequestGracefulExitForSelfUpdate();
}
