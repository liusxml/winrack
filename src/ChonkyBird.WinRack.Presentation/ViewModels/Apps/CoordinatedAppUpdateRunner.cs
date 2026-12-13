using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// Scoped partition of selected Scoop installs against a coordinator occupancy plan.
/// </summary>
internal sealed record ScopedUpdatePlan(
    List<ScoopInstalledApp> IdleCandidates,
    List<RunningAppOccupancy> ScopedOccupied);

/// <summary>
/// Outcome of executing an idle Scoop update batch, preserving both successful apps and any failure message.
/// </summary>
internal sealed record IdleBatchExecutionOutcome(
    List<string> SucceededApps,
    List<string> FailedApps,
    string? ErrorMessage)
{
    public bool HasFailures => FailedApps.Count > 0 || !string.IsNullOrWhiteSpace(ErrorMessage);
}

/// <summary>
/// Shared Presentation helper executing P1 unoccupied Scoop batch updates and presenting
/// <see cref="RunningAppsUpdateDialogViewModel"/> when any target apps are locked by running processes.
/// </summary>
internal static class CoordinatedAppUpdateRunner
{
    private readonly record struct ScopedAppKey(string Name, bool IsGlobal)
    {
        public bool Equals(ScopedAppKey other)
            => IsGlobal == other.IsGlobal &&
               string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Name), IsGlobal);
    }

    public static Task<bool> ConfirmUserOnlyGlobalUpdateAsync(
        IDialogService dialogService,
        ErrorCodeLocalizer errorCodeLocalizer,
        CancellationToken cancellationToken)
    {
        var loc = errorCodeLocalizer.Localization;
        var title = loc.GetStringOrFallback(
            "Dialog_UpdateAllUserOnly_Title",
            "Global Scoop updates require Administrator");
        var message = loc.GetStringOrFallback(
            "Dialog_UpdateAllUserOnly_Message",
            "Global Scoop packages cannot be updated without Administrator privileges. Update user-scoped Scoop apps only?");
        var primaryAction = loc.GetStringOrFallback(
            "Dialog_UpdateAllUserOnly_PrimaryAction",
            "Update user apps only");
        return dialogService.ShowConfirmationAsync(title, message, primaryAction, closeActionText: null, cancellationToken);
    }

    public static ScopedUpdatePlan PartitionScopedPlan(
        IReadOnlyList<ScoopInstalledApp> candidates,
        AppUpdateBatchPlan plan)
    {
        var occupiedByScope = new Dictionary<ScopedAppKey, RunningAppOccupancy>();
        var anyOccupiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var occ in plan.OccupiedApps)
        {
            anyOccupiedNames.Add(occ.AppName);
            occupiedByScope.TryAdd(new ScopedAppKey(occ.AppName, occ.IsGlobalScope), occ);
        }

        var readyNames = new HashSet<string>(plan.ReadyToUpdateApps, StringComparer.OrdinalIgnoreCase);
        var seenCandidates = new HashSet<ScopedAppKey>();
        var idleCandidates = new List<ScoopInstalledApp>();
        var scopedOccupied = new List<RunningAppOccupancy>();

        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate.Name, "winrack", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = new ScopedAppKey(candidate.Name, candidate.Scope == ScoopScope.Global);
            if (!seenCandidates.Add(key))
            {
                continue;
            }

            if (occupiedByScope.TryGetValue(key, out var occupancy))
            {
                scopedOccupied.Add(occupancy);
            }
            else if (readyNames.Contains(candidate.Name) || anyOccupiedNames.Contains(candidate.Name))
            {
                // Coordinator suppresses names when *any* scope is occupied; if only the opposite scope is occupied,
                // this requested install is idle and remains eligible for the idle batch.
                idleCandidates.Add(candidate);
            }
        }

        return new ScopedUpdatePlan(idleCandidates, scopedOccupied);
    }

    public static async Task<IdleBatchExecutionOutcome> ExecuteIdleBatchUpdatesAsync(
        IAppUpdateCoordinator updateCoordinator,
        IScoopCommandExecutor? commandExecutor,
        WinRackSettingsStore settingsStore,
        TaskDrawerViewModel taskDrawer,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IReadOnlyList<ScoopInstalledApp> idleCandidates,
        Action<string?> setError,
        CancellationToken cancellationToken)
    {
        var safeUpdatedApps = new List<string>();
        var failedAppNames = new List<string>();
        if (idleCandidates.Count == 0)
        {
            return new IdleBatchExecutionOutcome(safeUpdatedApps, failedAppNames, null);
        }

        var userIdleApps = idleCandidates
            .Where(static app => app.Scope == ScoopScope.User)
            .Select(static app => app.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var globalIdleApps = idleCandidates
            .Where(static app => app.Scope == ScoopScope.Global)
            .Select(static app => app.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var userNameSet = new HashSet<string>(userIdleApps, StringComparer.OrdinalIgnoreCase);

        var totalPlanned = userIdleApps.Length + globalIdleApps.Length;
        var taskTitle = errorCodeLocalizer.Localization.FormatOrFallback(
            "Task_UpdateIdleBatchTitle",
            $"Updating {totalPlanned} idle Scoop app(s)",
            totalPlanned);
        var commandParts = userIdleApps
            .Select(static name => $"scoop update {name}")
            .Concat(globalIdleApps.Select(static name => $"scoop update {name} --global"));
        var commandSummary = string.Join(" && ", commandParts);

        var taskOutcome = await taskDrawer.RunTaskAsync(
            taskTitle,
            commandSummary,
            async (onLine, ct) =>
            {
                if (userIdleApps.Length > 0)
                {
                    var idleResult = await updateCoordinator
                        .ExecuteIdleUpdatesAsync(userIdleApps, onLine, ct)
                        .ConfigureAwait(false);
                    if (!idleResult.TryGetSuccess(out var batch))
                    {
                        idleResult.TryGetFailure(out var failure);
                        return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
                    }

                    safeUpdatedApps.AddRange(batch.SucceededApps);
                    failedAppNames.AddRange(batch.FailedApps.Keys);
                }

                if (globalIdleApps.Length > 0)
                {
                    if (commandExecutor is null)
                    {
                        foreach (var globalName in globalIdleApps)
                        {
                            failedAppNames.Add(FormatGlobalDisplayName(globalName, userNameSet));
                        }

                        return WinRackResult.Ok();
                    }

                    var settingsResult = await ScoopCommandTaskRunner
                        .LoadActiveSettingsAsync(settingsStore, ct)
                        .ConfigureAwait(false);
                    if (!settingsResult.TryGetSuccess(out var settings))
                    {
                        settingsResult.TryGetFailure(out var settingsFailure);
                        return WinRackResult.Fail(settingsFailure.Code, settingsFailure.Detail, settingsFailure.Parameters);
                    }

                    foreach (var globalName in globalIdleApps)
                    {
                        var displayName = FormatGlobalDisplayName(globalName, userNameSet);
                        var argsRes = ScoopCommandBuilder.BuildUpdateArgs(globalName, global: true);
                        if (!argsRes.TryGetSuccess(out var args))
                        {
                            failedAppNames.Add(displayName);
                            continue;
                        }

                        var execRes = await commandExecutor.ExecuteAsync(
                            args,
                            new ScoopCommandExecutionOptions
                            {
                                IsWriteOperation = true,
                                Settings = settings,
                                OnOutputLine = onLine,
                            },
                            ct).ConfigureAwait(false);
                        if (execRes.TryGetSuccess(out var completed) && completed.ExitCode == 0)
                        {
                            safeUpdatedApps.Add(displayName);
                        }
                        else
                        {
                            failedAppNames.Add(displayName);
                        }
                    }
                }

                return WinRackResult.Ok();
            },
            cancellationToken).ConfigureAwait(false);

        string? errorMessage = null;
        if (taskOutcome.TryGetFailure(out var taskFailure))
        {
            errorMessage = errorCodeLocalizer.FormatFailure(taskFailure);
            await uiDispatcher.EnqueueAsync(() => setError(errorMessage)).ConfigureAwait(false);
        }
        else if (failedAppNames.Count > 0)
        {
            var failedList = string.Join(", ", failedAppNames);
            errorMessage = errorCodeLocalizer.Localization.FormatOrFallback(
                "Apps_IdleBatchPartialFailure",
                $"Some idle apps failed to update: {failedList}.",
                failedList);
            await uiDispatcher.EnqueueAsync(() => setError(errorMessage)).ConfigureAwait(false);
        }

        return new IdleBatchExecutionOutcome(safeUpdatedApps, failedAppNames, errorMessage);
    }

    private static string FormatGlobalDisplayName(string globalName, HashSet<string> userNameSet)
        => userNameSet.Contains(globalName) ? $"{globalName} (global)" : globalName;

    public static async Task<bool> PresentOccupiedAppsDialogAsync(
        IAppUpdateCoordinator updateCoordinator,
        IDialogService dialogService,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IReadOnlyList<ScoopInstalledApp> installedCatalog,
        IReadOnlyList<string> safeUpdatedApps,
        IReadOnlyList<RunningAppOccupancy> occupiedApps,
        bool containsWinRackSelf,
        CancellationToken cancellationToken)
    {
        if (occupiedApps.Count == 0)
        {
            return false;
        }

        var items = occupiedApps
            .Select(occ =>
            {
                var matchedApp = installedCatalog.FirstOrDefault(a =>
                    string.Equals(a.Name, occ.AppName, StringComparison.OrdinalIgnoreCase) &&
                    (a.Scope == ScoopScope.Global) == occ.IsGlobalScope)
                    ?? installedCatalog.FirstOrDefault(a =>
                        string.Equals(a.Name, occ.AppName, StringComparison.OrdinalIgnoreCase));

                return new OccupiedAppUpdateItemViewModel(
                    occ,
                    matchedApp?.Version,
                    matchedApp?.LatestVersion,
                    errorCodeLocalizer.Localization);
            })
            .ToArray();

        var dialogVm = new RunningAppsUpdateDialogViewModel(
            updateCoordinator,
            safeUpdatedApps,
            items,
            containsWinRackSelf,
            errorCodeLocalizer,
            uiDispatcher);

        _ = await dialogService
            .ShowCustomDialogAsync<bool>(dialogVm, cancellationToken)
            .ConfigureAwait(false);

        return dialogVm.AnyAppUpdated;
    }
}
