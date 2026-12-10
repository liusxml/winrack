using System.ComponentModel;
using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ProcessOutputLine = ChonkyBird.WinRack.Core.Foundation.Execution.ProcessOutputLine;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Default GUI-only implementation of <see cref="IAppUpdateCoordinator"/>.
/// Splits unoccupied Scoop updates from running apps on demand, coordinates user-approved graceful close,
/// optional force kill of same-elevation non-shell processes, Scoop update execution, and fresh-environment
/// relaunch through the stable <c>current</c> junction.
/// </summary>
public sealed class AppUpdateCoordinator : IAppUpdateCoordinator
{
    /// <summary>
    /// Default timeout waiting for processes to exit gracefully after receiving <c>WM_CLOSE</c>.
    /// </summary>
    public static readonly TimeSpan DefaultGracefulCloseTimeout = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan ForceKillExitWaitTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ExitPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IRunningAppProcessInspector _processInspector;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopCommandExecutor _scoopCommandExecutor;
    private readonly IFreshEnvironmentProvider _freshEnvironmentProvider;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<int, bool> _requestGracefulClose;
    private readonly Func<int, bool> _forceKillProcess;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Func<ProcessStartInfo, WinRackResult<int?>> _relaunchStarter;

    /// <summary>
    /// Initializes a new <see cref="AppUpdateCoordinator"/>.
    /// </summary>
    /// <param name="processInspector">On-demand Scoop process occupancy inspector.</param>
    /// <param name="scoopPathResolver">Scoop path resolver locating User and Global <c>apps/</c> directories.</param>
    /// <param name="scoopCommandExecutor">Scoop CLI executor.</param>
    /// <param name="freshEnvironmentProvider">Fresh environment provider for post-update app relaunches.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customScoopRoot</c>.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="requestGracefulClose">Optional graceful-close seam for testing (defaults to <see cref="Process.CloseMainWindow"/>).</param>
    /// <param name="forceKillProcess">Optional force-terminate seam for testing (defaults to <see cref="Process.Kill()"/>).</param>
    /// <param name="isProcessAlive">Optional liveness probe seam for testing.</param>
    /// <param name="relaunchStarter">Optional process starter seam for testing post-update relaunch.</param>
    public AppUpdateCoordinator(
        IRunningAppProcessInspector processInspector,
        IScoopPathResolver scoopPathResolver,
        IScoopCommandExecutor scoopCommandExecutor,
        IFreshEnvironmentProvider freshEnvironmentProvider,
        WinRackSettingsStore? settingsStore = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        Func<int, bool>? requestGracefulClose = null,
        Func<int, bool>? forceKillProcess = null,
        Func<int, bool>? isProcessAlive = null,
        Func<ProcessStartInfo, WinRackResult<int?>>? relaunchStarter = null)
    {
        ArgumentNullException.ThrowIfNull(processInspector);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopCommandExecutor);
        ArgumentNullException.ThrowIfNull(freshEnvironmentProvider);

        _processInspector = processInspector;
        _scoopPathResolver = scoopPathResolver;
        _scoopCommandExecutor = scoopCommandExecutor;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _settingsStore = settingsStore;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requestGracefulClose = requestGracefulClose ?? DefaultRequestGracefulClose;
        _forceKillProcess = forceKillProcess ?? DefaultForceKillProcess;
        _isProcessAlive = isProcessAlive ?? DefaultIsProcessAlive;
        _relaunchStarter = relaunchStarter ?? DefaultStartProcess;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<AppUpdateBatchPlan>> AnalyzeUpdateBatchAsync(
        IReadOnlyList<string> targetAppNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetAppNames);
        cancellationToken.ThrowIfCancellationRequested();

        var distinctApps = new List<string>(targetAppNames.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containsWinRackSelf = false;

        foreach (var rawName in targetAppNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var trimmed = rawName.Trim();
            if (!ScoopCommandBuilder.IsValidBucketOrAppName(trimmed))
            {
                return WinRackResult.Fail<AppUpdateBatchPlan>(
                    WinRackErrorCode.ValidationFailed,
                    $"Invalid Scoop application name '{trimmed}' in update batch.");
            }

            if (string.Equals(trimmed, "winrack", StringComparison.OrdinalIgnoreCase))
            {
                containsWinRackSelf = true;
                continue;
            }

            if (seen.Add(trimmed))
            {
                distinctApps.Add(trimmed);
            }
        }

        if (distinctApps.Count == 0)
        {
            return WinRackResult.Ok(new AppUpdateBatchPlan([], [], containsWinRackSelf));
        }

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var occupancyResult = await _processInspector
            .InspectOccupiedAppsAsync(distinctApps, settings, cancellationToken)
            .ConfigureAwait(false);
        if (!occupancyResult.TryGetSuccess(out var occupiedApps))
        {
            occupancyResult.TryGetFailure(out var occFailure);
            return WinRackResult.Fail<AppUpdateBatchPlan>(occFailure.Code, occFailure.Detail, occFailure.Parameters);
        }

        var occupiedSet = occupiedApps
            .Select(static o => o.AppName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var readyApps = distinctApps
            .Where(name => !occupiedSet.Contains(name))
            .ToArray();

        return WinRackResult.Ok(new AppUpdateBatchPlan(readyApps, occupiedApps, containsWinRackSelf));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IdleBatchUpdateResult>> ExecuteIdleUpdatesAsync(
        IReadOnlyList<string> idleApps,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(idleApps);
        cancellationToken.ThrowIfCancellationRequested();

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var succeeded = new List<string>(idleApps.Count);
        var failed = new Dictionary<string, WinRackFailure>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawName in idleApps)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var appName = rawName.Trim();
            if (string.Equals(appName, "winrack", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var argsRes = ScoopCommandBuilder.BuildUpdateArgs(appName);
            if (!argsRes.TryGetSuccess(out var updateArgs))
            {
                argsRes.TryGetFailure(out var argFailure);
                failed[appName] = argFailure;
                continue;
            }

            var execRes = await _scoopCommandExecutor.ExecuteAsync(
                updateArgs,
                new ScoopCommandExecutionOptions
                {
                    IsWriteOperation = true,
                    OnOutputLine = onOutputLine,
                    Settings = settings,
                },
                cancellationToken).ConfigureAwait(false);

            if (!execRes.TryGetSuccess(out var exec))
            {
                execRes.TryGetFailure(out var execFailure);
                failed[appName] = execFailure;
                continue;
            }

            if (exec.ExitCode != 0)
            {
                failed[appName] = new WinRackFailure(
                    WinRackErrorCode.GeneralError,
                    $"Scoop update '{appName}' exited with code {exec.ExitCode}.");
                continue;
            }

            succeeded.Add(appName);
        }

        return WinRackResult.Ok(new IdleBatchUpdateResult(succeeded, failed));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<OccupiedAppUpdateResult>> CoordinateOccupiedAppUpdateAsync(
        OccupiedAppUpdateRequest request,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ScoopCommandBuilder.IsValidBucketOrAppName(request.AppName))
        {
            return WinRackResult.Fail<OccupiedAppUpdateResult>(
                WinRackErrorCode.ValidationFailed,
                $"Invalid Scoop application name '{request.AppName}'.");
        }

        var appName = request.AppName.Trim();
        if (string.Equals(appName, "winrack", StringComparison.OrdinalIgnoreCase))
        {
            return WinRackResult.Fail<OccupiedAppUpdateResult>(
                WinRackErrorCode.SelfUpdateRequiresExternalShell,
                "Use detached GUI self-update to update WinRack itself.");
        }

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var initialOccupancyRes = await _processInspector
            .InspectOccupiedAppsAsync([appName], settings, cancellationToken)
            .ConfigureAwait(false);
        if (!initialOccupancyRes.TryGetSuccess(out var initialOccupancies))
        {
            initialOccupancyRes.TryGetFailure(out var inspectFailure);
            return WinRackResult.Fail<OccupiedAppUpdateResult>(
                inspectFailure.Code,
                inspectFailure.Detail,
                inspectFailure.Parameters);
        }

        var initialMatch = initialOccupancies.FirstOrDefault(o =>
            string.Equals(o.AppName, appName, StringComparison.OrdinalIgnoreCase) &&
            o.IsGlobalScope == request.IsGlobalScope)
            ?? initialOccupancies.FirstOrDefault(o =>
                string.Equals(o.AppName, appName, StringComparison.OrdinalIgnoreCase));

        var relaunchCandidatePath = ResolveRelaunchCandidatePath(initialMatch, settings, appName, request.IsGlobalScope);

        var closedGracefullyCount = 0;
        var forceTerminatedCount = 0;

        if (initialMatch is not null)
        {
            var closeable = initialMatch.Processes
                .Where(static p => !p.IsElevatedOrInaccessible && !p.IsInteractiveShellOrTerminal)
                .ToArray();

            if (request.AllowGracefulClose && closeable.Length > 0)
            {
                var requestedPids = closeable
                    .Select(static proc => proc.ProcessId)
                    .Where(pid => _requestGracefulClose(pid))
                    .ToList();

                if (requestedPids.Count > 0)
                {
                    var timeout = request.GracefulCloseTimeout ?? DefaultGracefulCloseTimeout;
                    closedGracefullyCount = await WaitForProcessesToExitAsync(requestedPids, timeout, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (request.AllowForceKillAfterGracefulTimeout && closeable.Length > 0)
            {
                var survivors = closeable
                    .Select(static p => p.ProcessId)
                    .Where(pid => _isProcessAlive(pid))
                    .ToArray();

                if (survivors.Length > 0)
                {
                    var killedPids = survivors
                        .Where(pid => _forceKillProcess(pid))
                        .ToList();

                    if (killedPids.Count > 0)
                    {
                        forceTerminatedCount = await WaitForProcessesToExitAsync(killedPids, ForceKillExitWaitTimeout, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        // Re-verify occupancy before running Scoop update so we never corrupt files locked by elevated/shell processes.
        var postCloseRes = await _processInspector
            .InspectOccupiedAppsAsync([appName], settings, cancellationToken)
            .ConfigureAwait(false);
        if (!postCloseRes.TryGetSuccess(out var remainingOccupancies))
        {
            postCloseRes.TryGetFailure(out var postFail);
            return WinRackResult.Fail<OccupiedAppUpdateResult>(postFail.Code, postFail.Detail, postFail.Parameters);
        }

        var remainingPids = remainingOccupancies
            .SelectMany(static o => o.Processes)
            .Select(static p => p.ProcessId)
            .Distinct()
            .ToArray();

        if (remainingPids.Length > 0)
        {
            var busyFailure = new WinRackFailure(
                WinRackErrorCode.LockBusy,
                $"Application '{appName}' still has {remainingPids.Length} running process(es) locking its files.");

            await WriteAuditBestEffortAsync(
                "app.update.coordinate",
                appName,
                AuditOutcome.Rejected,
                busyFailure.Code,
                busyFailure.Detail).ConfigureAwait(false);

            return WinRackResult.Ok(new OccupiedAppUpdateResult(
                appName,
                UpdateSucceeded: false,
                closedGracefullyCount,
                forceTerminatedCount,
                remainingPids,
                Failure: busyFailure));
        }

        var updateArgsRes = ScoopCommandBuilder.BuildUpdateArgs(appName, global: request.IsGlobalScope);
        if (!updateArgsRes.TryGetSuccess(out var updateArgs))
        {
            updateArgsRes.TryGetFailure(out var argFail);
            return WinRackResult.Fail<OccupiedAppUpdateResult>(argFail.Code, argFail.Detail, argFail.Parameters);
        }

        var execRes = await _scoopCommandExecutor.ExecuteAsync(
            updateArgs,
            new ScoopCommandExecutionOptions
            {
                IsWriteOperation = true,
                OnOutputLine = onOutputLine,
                Settings = settings,
            },
            cancellationToken).ConfigureAwait(false);

        if (!execRes.TryGetSuccess(out var exec))
        {
            execRes.TryGetFailure(out var execFailure);
            await WriteAuditBestEffortAsync("app.update.coordinate", appName, AuditOutcome.Failed, execFailure.Code, execFailure.Detail)
                .ConfigureAwait(false);
            return WinRackResult.Ok(new OccupiedAppUpdateResult(
                appName,
                UpdateSucceeded: false,
                closedGracefullyCount,
                forceTerminatedCount,
                [],
                Failure: execFailure));
        }

        if (exec.ExitCode != 0)
        {
            var exitFailure = new WinRackFailure(
                WinRackErrorCode.GeneralError,
                $"Scoop update '{appName}' exited with code {exec.ExitCode}.");
            await WriteAuditBestEffortAsync("app.update.coordinate", appName, AuditOutcome.Failed, exitFailure.Code, exitFailure.Detail)
                .ConfigureAwait(false);
            return WinRackResult.Ok(new OccupiedAppUpdateResult(
                appName,
                UpdateSucceeded: false,
                closedGracefullyCount,
                forceTerminatedCount,
                [],
                Failure: exitFailure));
        }

        string? relaunchedPath = null;
        int? relaunchedPid = null;
        if (request.RelaunchAfterUpdate &&
            !string.IsNullOrWhiteSpace(relaunchCandidatePath) &&
            LocalPathGuard.TryNormalizeLocalPath(relaunchCandidatePath, out var safeRelaunchPath) &&
            File.Exists(safeRelaunchPath))
        {
            var relaunchRes = LaunchWithFreshEnvironment(safeRelaunchPath);
            if (relaunchRes.TryGetSuccess(out var startedPid))
            {
                relaunchedPath = safeRelaunchPath;
                relaunchedPid = startedPid;
            }
        }

        await WriteAuditBestEffortAsync(
            "app.update.coordinate",
            appName,
            AuditOutcome.Success,
            WinRackErrorCode.None,
            $"graceful={closedGracefullyCount};forced={forceTerminatedCount};relaunched={relaunchedPath is not null}").ConfigureAwait(false);

        return WinRackResult.Ok(new OccupiedAppUpdateResult(
            appName,
            UpdateSucceeded: true,
            closedGracefullyCount,
            forceTerminatedCount,
            [],
            relaunchedPath,
            relaunchedPid));
    }

    private string? ResolveRelaunchCandidatePath(
        RunningAppOccupancy? occupancy,
        WinRackSettings? settings,
        string appName,
        bool isGlobalScope)
    {
        if (occupancy is null || occupancy.Processes.Count == 0)
        {
            return null;
        }

        var primaryProcess = occupancy.Processes.FirstOrDefault(static p => p.HasMainWindow && !p.IsInteractiveShellOrTerminal)
            ?? occupancy.Processes.FirstOrDefault(static p => !p.IsInteractiveShellOrTerminal);
        if (primaryProcess is null)
        {
            return null;
        }

        if (!_scoopPathResolver.Resolve(settings).TryGetSuccess(out var roots))
        {
            return null;
        }

        var rootDir = (occupancy.IsGlobalScope || isGlobalScope) ? roots.GlobalRoot : roots.UserRoot;
        if (string.IsNullOrWhiteSpace(rootDir))
        {
            return null;
        }

        var appsRoot = Path.Combine(rootDir, "apps");
        return RunningAppProcessInspector.RemapExecutableToCurrentJunction(
            primaryProcess.FullImagePath,
            appsRoot,
            appName);
    }

    private WinRackResult<int?> LaunchWithFreshEnvironment(string safeExecutablePath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = safeExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(safeExecutablePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
        };

        startInfo.Environment.Clear();
        foreach (var pair in _freshEnvironmentProvider.GetFreshEnvironment())
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        return _relaunchStarter(startInfo);
    }

    private async ValueTask<int> WaitForProcessesToExitAsync(
        List<int> processIds,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var effectiveTimeout = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var exitedCount = processIds.Count(pid => !_isProcessAlive(pid));
            if (exitedCount == processIds.Count || Stopwatch.GetElapsedTime(startTimestamp) >= effectiveTimeout)
            {
                return exitedCount;
            }

            await Task.Delay(ExitPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<WinRackSettings?> TryLoadSettingsReadOnlyAsync(CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return null;
        }

        var loaded = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
        return loaded.TryGetSuccess(out var state) ? state.Settings : null;
    }

    private static bool DefaultRequestGracefulClose(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            return proc.CloseMainWindow();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static bool DefaultForceKillProcess(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static bool DefaultIsProcessAlive(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return true;
        }
    }

    private static WinRackResult<int?> DefaultStartProcess(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo);
            return WinRackResult.Ok(process?.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return WinRackResult.Fail<int?>(WinRackErrorCode.GeneralError, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail)
    {
        if (_auditLogWriter is null)
        {
            return;
        }

        try
        {
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    ProcessRole.Gui,
                    operation,
                    SensitiveDataRedactor.Redact(target),
                    outcome,
                    errorCode,
                    SensitiveDataRedactor.Redact(detail)),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort update coordination.
        }
    }
}
