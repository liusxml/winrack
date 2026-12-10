using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Result of on-demand P1 update batch analysis splitting idle apps, occupied apps, and WinRack self-update.
/// </summary>
/// <param name="ReadyToUpdateApps">Non-occupied, non-WinRack Scoop apps safe to update immediately.</param>
/// <param name="OccupiedApps">Scoop apps currently locked by running processes requiring user-approved coordination.</param>
/// <param name="ContainsWinRackSelf"><see langword="true"/> when <c>winrack</c> was present in the target list and split out for P2 detached self-update.</param>
public sealed record AppUpdateBatchPlan(
    IReadOnlyList<string> ReadyToUpdateApps,
    IReadOnlyList<RunningAppOccupancy> OccupiedApps,
    bool ContainsWinRackSelf);

/// <summary>
/// Captures the per-app update execution outcome for a batch of unoccupied Scoop applications.
/// </summary>
/// <param name="SucceededApps">Applications that updated cleanly.</param>
/// <param name="FailedApps">Applications that failed to update, mapped to their structured failures.</param>
public sealed record IdleBatchUpdateResult(
    IReadOnlyList<string> SucceededApps,
    IReadOnlyDictionary<string, WinRackFailure> FailedApps);

/// <summary>
/// Describes a user-confirmed P1 update coordination request for a single currently running Scoop application.
/// </summary>
/// <param name="AppName">Target Scoop application name.</param>
/// <param name="IsGlobalScope"><see langword="true"/> when targeting Scoop's global scope (<c>--global</c>).</param>
/// <param name="AllowGracefulClose"><see langword="true"/> to send <c>CloseMainWindow</c> to eligible same-elevation processes.</param>
/// <param name="AllowForceKillAfterGracefulTimeout">
/// <see langword="true"/> ONLY after explicit secondary user confirmation to force-terminate remaining
/// same-elevation, non-shell processes if graceful close times out.
/// </param>
/// <param name="RelaunchAfterUpdate"><see langword="true"/> to relaunch the previously running executable via the <c>current</c> junction with a fresh environment after a successful update.</param>
/// <param name="GracefulCloseTimeout">Optional timeout waiting for graceful window exit; defaults to 6 seconds.</param>
public sealed record OccupiedAppUpdateRequest(
    string AppName,
    bool IsGlobalScope = false,
    bool AllowGracefulClose = true,
    bool AllowForceKillAfterGracefulTimeout = false,
    bool RelaunchAfterUpdate = true,
    TimeSpan? GracefulCloseTimeout = null);

/// <summary>
/// Summarizes the outcome of a P1 coordinated update for an occupied Scoop application.
/// </summary>
/// <param name="AppName">Target Scoop application name.</param>
/// <param name="UpdateSucceeded"><see langword="true"/> when <c>scoop update</c> completed with exit code 0.</param>
/// <param name="ClosedGracefullyCount">Number of processes that exited after <c>CloseMainWindow</c>.</param>
/// <param name="ForceTerminatedCount">Number of same-elevation processes force-terminated after explicit opt-in.</param>
/// <param name="RemainingBlockingProcessIds">PIDs that remained open and prevented updating (for example elevated apps, interactive shells, or unsaved documents).</param>
/// <param name="RelaunchedExecutablePath">Stable <c>current</c>-junction executable path relaunched after update, if any.</param>
/// <param name="RelaunchedProcessId">PID of the relaunched process, if started.</param>
/// <param name="Failure">Structured failure when coordination or update did not succeed.</param>
public sealed record OccupiedAppUpdateResult(
    string AppName,
    bool UpdateSucceeded,
    int ClosedGracefullyCount,
    int ForceTerminatedCount,
    IReadOnlyList<int> RemainingBlockingProcessIds,
    string? RelaunchedExecutablePath = null,
    int? RelaunchedProcessId = null,
    WinRackFailure? Failure = null);

/// <summary>
/// GUI-only P1 update coordinator that analyzes running Scoop apps on demand, updates unoccupied apps first,
/// and orchestrates user-approved graceful close, Scoop update, and fresh-environment relaunch via <c>current</c> junctions.
/// </summary>
public interface IAppUpdateCoordinator
{
    /// <summary>
    /// Scans running processes on demand and partitions <paramref name="targetAppNames"/> into unoccupied apps,
    /// occupied apps, and WinRack self-update separation.
    /// </summary>
    /// <param name="targetAppNames">Candidate Scoop application names to update.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Partitioned <see cref="AppUpdateBatchPlan"/> or structured failure.</returns>
    ValueTask<WinRackResult<AppUpdateBatchPlan>> AnalyzeUpdateBatchAsync(
        IReadOnlyList<string> targetAppNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates unoccupied non-WinRack Scoop applications sequentially using discrete per-app <c>scoop update &lt;app&gt;</c>
    /// invocations so occupied apps and <c>winrack</c> itself are never touched.
    /// </summary>
    /// <param name="idleApps">Unoccupied Scoop application names.</param>
    /// <param name="onOutputLine">Optional streaming output callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Per-app update summary or structured failure.</returns>
    ValueTask<WinRackResult<IdleBatchUpdateResult>> ExecuteIdleUpdatesAsync(
        IReadOnlyList<string> idleApps,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes user-approved P1 coordination for a single occupied Scoop application: graceful close wait,
    /// optional secondary-confirmed force kill of same-elevation non-shell processes, re-verification,
    /// <c>scoop update &lt;app&gt;</c>, and optional fresh-environment relaunch via the <c>current</c> junction.
    /// </summary>
    /// <param name="request">Coordinated update request and explicit close/relaunch flags.</param>
    /// <param name="onOutputLine">Optional streaming output callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed <see cref="OccupiedAppUpdateResult"/> or structured validation failure.</returns>
    ValueTask<WinRackResult<OccupiedAppUpdateResult>> CoordinateOccupiedAppUpdateAsync(
        OccupiedAppUpdateRequest request,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);
}
