using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Describes whether the currently running <c>WinRack.App.exe</c> installation is eligible for GUI-only
/// P2 detached single-shot Scoop self-update.
/// </summary>
/// <param name="IsEligible"><see langword="true"/> when running inside a Scoop-managed <c>apps\winrack\</c> directory and Scoop + Windows PowerShell 5.1 are available.</param>
/// <param name="IsGlobalScope"><see langword="true"/> when the Scoop-managed WinRack instance resides under Scoop's global root.</param>
/// <param name="ScoopScriptPath">Resolved local path to <c>scoop.ps1</c>, if eligible.</param>
/// <param name="RelaunchExecutablePath">Stable <c>&lt;ScoopRoot&gt;\apps\winrack\current\WinRack.App.exe</c> relaunch path, if eligible.</param>
/// <param name="Reason">Human-readable reason when <paramref name="IsEligible"/> is <see langword="false"/>.</param>
public sealed record DetachedSelfUpdateEligibility(
    bool IsEligible,
    bool IsGlobalScope,
    string? ScoopScriptPath,
    string? RelaunchExecutablePath,
    string? Reason = null);

/// <summary>
/// Options controlling a single-shot detached GUI self-update launch.
/// </summary>
/// <param name="ParentProcessId">Current <c>WinRack.App.exe</c> PID that the updater waits to exit before calling Scoop.</param>
/// <param name="WaitForParentTimeoutSeconds">Maximum seconds the updater waits for the parent PID to exit (clamped to 3–60s; default 15s).</param>
/// <param name="RelaunchAfterUpdate"><see langword="true"/> to relaunch updated <c>current\WinRack.App.exe</c> after Scoop succeeds.</param>
/// <param name="CurrentExecutablePath">Optional executable path override for testing; defaults to <see cref="Environment.ProcessPath"/>.</param>
public sealed record DetachedSelfUpdateOptions(
    int ParentProcessId,
    int WaitForParentTimeoutSeconds = 15,
    bool RelaunchAfterUpdate = true,
    string? CurrentExecutablePath = null);

/// <summary>
/// Captures the launched detached single-shot updater process details.
/// </summary>
/// <param name="UpdaterProcessId">PID of the detached short-lived updater process, if available.</param>
/// <param name="ScriptPath">Temporary self-deleting updater script path.</param>
/// <param name="TargetRelaunchExecutablePath">Stable <c>current\WinRack.App.exe</c> path to relaunch upon success.</param>
public sealed record DetachedSelfUpdateLaunchResult(
    int? UpdaterProcessId,
    string ScriptPath,
    string TargetRelaunchExecutablePath);

/// <summary>
/// GUI-only P2 self-update launcher that spawns a single-shot detached updater outside <see cref="Foundation.Interop.Win32JobObject"/>
/// to wait for the current <c>WinRack.App.exe</c> PID to exit (15s timeout), run <c>scoop update winrack</c> via Windows
/// PowerShell 5.1, relaunch the updated <c>current\WinRack.App.exe</c>, delete its temp script, and exit immediately.
/// </summary>
public interface IDetachedSelfUpdateLauncher
{
    /// <summary>
    /// Evaluates whether the running <c>WinRack.App.exe</c> resides inside a Scoop-managed directory eligible for P2 self-update.
    /// </summary>
    /// <param name="currentExecutablePath">Optional executable path override; defaults to <see cref="Environment.ProcessPath"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Eligibility details.</returns>
    ValueTask<WinRackResult<DetachedSelfUpdateEligibility>> CheckEligibilityAsync(
        string? currentExecutablePath = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Spawns the short-lived detached single-shot updater outside <see cref="Foundation.Interop.Win32JobObject"/>.
    /// The GUI host must immediately release locks, stop watchers, and exit after this method returns success.
    /// </summary>
    /// <param name="options">Parent PID, wait timeout, and relaunch preferences.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Launched updater metadata or structured failure.</returns>
    ValueTask<WinRackResult<DetachedSelfUpdateLaunchResult>> LaunchDetachedSelfUpdateAsync(
        DetachedSelfUpdateOptions options,
        CancellationToken cancellationToken = default);
}
