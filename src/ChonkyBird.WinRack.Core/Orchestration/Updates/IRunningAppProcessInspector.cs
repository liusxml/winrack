using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Describes a single running process occupying files inside a Scoop application directory.
/// </summary>
/// <param name="ProcessId">Operating system process identifier.</param>
/// <param name="ExecutableName">Executable file name (for example <c>Code.exe</c>).</param>
/// <param name="FullImagePath">Normalized full executable path under <c>&lt;ScoopRoot&gt;\apps\&lt;app&gt;\</c>.</param>
/// <param name="HasMainWindow"><see langword="true"/> when the process exposes a top-level window handle eligible for graceful <c>WM_CLOSE</c>.</param>
/// <param name="IsElevatedOrInaccessible"><see langword="true"/> when the process runs with higher privilege or cannot be closed/terminated by the current token.</param>
/// <param name="IsInteractiveShellOrTerminal"><see langword="true"/> when the executable is an interactive shell or terminal host (<c>pwsh</c>, <c>powershell</c>, <c>WindowsTerminal</c>, <c>wt</c>, <c>cmd</c>) that must never be auto-closed.</param>
public sealed record RunningAppProcessMatch(
    int ProcessId,
    string ExecutableName,
    string FullImagePath,
    bool HasMainWindow,
    bool IsElevatedOrInaccessible,
    bool IsInteractiveShellOrTerminal);

/// <summary>
/// Summarizes active process occupancy for a single Scoop-managed application.
/// </summary>
/// <param name="AppName">Scoop application directory name.</param>
/// <param name="IsGlobalScope"><see langword="true"/> when matched under Scoop's global root; <see langword="false"/> for user root.</param>
/// <param name="Processes">Running processes occupying this application's installation directory.</param>
/// <param name="HasElevatedOrInaccessible"><see langword="true"/> if any occupying process is elevated or inaccessible.</param>
/// <param name="HasInteractiveShellOrTerminal"><see langword="true"/> if any occupying process is an interactive shell/terminal.</param>
public sealed record RunningAppOccupancy(
    string AppName,
    bool IsGlobalScope,
    IReadOnlyList<RunningAppProcessMatch> Processes,
    bool HasElevatedOrInaccessible,
    bool HasInteractiveShellOrTerminal);

/// <summary>
/// Strictly on-demand inspector that matches running Windows processes against Scoop application directories
/// (<c>&lt;ScoopRoot&gt;\apps\&lt;app&gt;\</c>) immediately before an update operation — never runs background polling.
/// </summary>
public interface IRunningAppProcessInspector
{
    /// <summary>
    /// Captures a single on-demand snapshot of running processes occupying any Scoop application directory
    /// (optionally filtered to <paramref name="filterAppNames"/>).
    /// </summary>
    /// <param name="filterAppNames">Optional subset of Scoop app names to inspect; <see langword="null"/> returns all occupied Scoop apps.</param>
    /// <param name="settings">Optional WinRack settings supplying <c>customScoopRoot</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Occupied Scoop applications mapped to their active processes, or structured failure.</returns>
    ValueTask<WinRackResult<IReadOnlyList<RunningAppOccupancy>>> InspectOccupiedAppsAsync(
        IReadOnlyCollection<string>? filterAppNames = null,
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default);
}
