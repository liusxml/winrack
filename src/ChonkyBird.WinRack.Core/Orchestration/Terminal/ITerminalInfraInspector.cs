using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// GUI-only orchestrator that inspects Windows Terminal, PowerShell 7, optional 5-item terminal kit components,
/// and per-user PowerShell environment variables, and provides controlled 2-ID allowlisted WinGet bootstrap
/// (<c>Microsoft.WindowsTerminal</c> and <c>Microsoft.PowerShell</c>).
/// </summary>
public interface ITerminalInfraInspector
{
    /// <summary>
    /// Probes Windows Terminal, PowerShell 7, WinGet, the 5 optional terminal kit packages, and PowerShell user
    /// environment variables strictly read-only.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Current <see cref="TerminalInfraSnapshot"/> or structured failure.</returns>
    ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates <c>POWERSHELL_TELEMETRY_OPTOUT</c> and <c>POWERSHELL_UPDATECHECK</c> under <c>HKCU\Environment</c>,
    /// recording a pre-change <see cref="Foundation.Persistence.ChangeTrigger.TerminalConfig"/> snapshot before writing.
    /// </summary>
    /// <param name="settings">Desired PowerShell environment variable toggles.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated <see cref="PowerShellEnvironmentSettings"/> or structured failure.</returns>
    ValueTask<WinRackResult<PowerShellEnvironmentSettings>> SetPowerShellEnvironmentSettingsAsync(
        PowerShellEnvironmentSettings settings,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Bootstraps one of the two allowlisted official Microsoft terminal packages (<c>Microsoft.WindowsTerminal</c>
    /// or <c>Microsoft.PowerShell</c>) via <c>winget.exe</c> using discrete non-interpolated arguments.
    /// </summary>
    /// <param name="target">Closed allowlisted target package.</param>
    /// <param name="onOutputLine">Optional streaming output callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Process execution result or structured failure.</returns>
    ValueTask<WinRackResult<ProcessExecutionResult>> BootstrapWithWinGetAsync(
        TerminalWinGetBootstrapTarget target,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs one or more packages from WinRack's closed 5-item optional terminal kit via Scoop
    /// (adding the official <c>nerd-fonts</c> bucket automatically only when <c>JetBrainsMono-NF</c> is requested).
    /// </summary>
    /// <param name="packageNames">Subset of allowlisted terminal kit package names.</param>
    /// <param name="onOutputLine">Optional streaming output callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success when every selected package installed cleanly, or the first structured failure.</returns>
    ValueTask<WinRackResult> InstallKitPackagesAsync(
        IReadOnlyList<string> packageNames,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);
}
