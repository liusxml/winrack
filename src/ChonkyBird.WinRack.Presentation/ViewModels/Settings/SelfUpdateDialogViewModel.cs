using CommunityToolkit.Mvvm.ComponentModel;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Settings;

/// <summary>
/// ViewModel payload presented inside the P2 detached single-shot GUI self-update confirmation dialog.
/// </summary>
public sealed partial class SelfUpdateDialogViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of <see cref="SelfUpdateDialogViewModel"/>.
    /// </summary>
    /// <param name="currentVersion">Current installed WinRack version string.</param>
    /// <param name="latestVersion">Target newer WinRack version string, if known.</param>
    /// <param name="relaunchExecutablePath">Stable <c>current\WinRack.App.exe</c> path to relaunch after update.</param>
    /// <param name="isGlobalScope">Whether WinRack is installed under Scoop's global root.</param>
    /// <param name="hasActiveBlockingTasks">Whether active write tasks currently block graceful exit.</param>
    /// <param name="waitForParentTimeoutSeconds">Detached updater parent-exit timeout in seconds (default 15).</param>
    public SelfUpdateDialogViewModel(
        string currentVersion,
        string? latestVersion,
        string relaunchExecutablePath,
        bool isGlobalScope,
        bool hasActiveBlockingTasks,
        int waitForParentTimeoutSeconds = 15)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(relaunchExecutablePath);

        CurrentVersion = currentVersion.Trim();
        LatestVersion = string.IsNullOrWhiteSpace(latestVersion) ? null : latestVersion.Trim();
        RelaunchExecutablePath = relaunchExecutablePath.Trim();
        IsGlobalScope = isGlobalScope;
        HasActiveBlockingTasks = hasActiveBlockingTasks;
        WaitForParentTimeoutSeconds = Math.Clamp(waitForParentTimeoutSeconds, 3, 60);
        RelaunchAfterUpdate = true;
    }

    /// <summary>
    /// Gets the current installed WinRack version string.
    /// </summary>
    public string CurrentVersion { get; }

    /// <summary>
    /// Gets the newer target WinRack version string, if available.
    /// </summary>
    public string? LatestVersion { get; }

    /// <summary>
    /// Gets a concise version transition header label (for example <c>v1.0.0 → v1.1.0</c>).
    /// </summary>
    public string VersionTransitionDisplay
        => string.IsNullOrWhiteSpace(LatestVersion)
            ? $"v{CurrentVersion}"
            : $"v{CurrentVersion} → v{LatestVersion}";

    /// <summary>
    /// Gets the stable <c>current\WinRack.App.exe</c> path that the detached updater relaunches upon success.
    /// </summary>
    public string RelaunchExecutablePath { get; }

    /// <summary>
    /// Gets a value indicating whether WinRack is installed in Scoop's global scope.
    /// </summary>
    public bool IsGlobalScope { get; }

    /// <summary>
    /// Gets a value indicating whether active lock-holding write tasks currently block launching self-update.
    /// </summary>
    public bool HasActiveBlockingTasks { get; }

    /// <summary>
    /// Gets a value indicating whether launching the detached self-updater is permitted right now.
    /// </summary>
    public bool CanConfirmSelfUpdate => !HasActiveBlockingTasks;

    /// <summary>
    /// Gets the timeout (in seconds) that the single-shot detached updater waits for the current PID to exit.
    /// </summary>
    public int WaitForParentTimeoutSeconds { get; }

    /// <summary>
    /// Gets or sets whether WinRack should automatically relaunch from <c>current\WinRack.App.exe</c> after updating.
    /// </summary>
    [ObservableProperty]
    public partial bool RelaunchAfterUpdate { get; set; }
}
