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
/// Shared Presentation helper executing P1 unoccupied Scoop batch updates and presenting
/// <see cref="RunningAppsUpdateDialogViewModel"/> when any target apps are locked by running processes.
/// </summary>
internal static class CoordinatedAppUpdateRunner
{
    public static async Task<List<string>> ExecuteIdleBatchUpdatesAsync(
        IAppUpdateCoordinator updateCoordinator,
        IScoopCommandExecutor? commandExecutor,
        WinRackSettingsStore settingsStore,
        TaskDrawerViewModel taskDrawer,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IReadOnlyList<string> readyToUpdateApps,
        IReadOnlyList<ScoopInstalledApp> candidates,
        Action<string?> setError,
        CancellationToken cancellationToken)
    {
        var safeUpdatedApps = new List<string>();
        if (readyToUpdateApps.Count == 0)
        {
            return safeUpdatedApps;
        }

        var candidateLookup = candidates
            .GroupBy(static app => app.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        var userIdleApps = readyToUpdateApps
            .Where(name => !candidateLookup.TryGetValue(name, out var app) || app.Scope == ScoopScope.User)
            .ToArray();
        var globalIdleApps = readyToUpdateApps
            .Where(name => candidateLookup.TryGetValue(name, out var app) && app.Scope == ScoopScope.Global)
            .ToArray();

        var taskTitle = errorCodeLocalizer.Localization.FormatOrFallback(
            "Task_UpdateIdleBatchTitle",
            $"Updating {readyToUpdateApps.Count} idle Scoop app(s)",
            readyToUpdateApps.Count);
        var commandSummary = string.Join(" && ", readyToUpdateApps.Select(static name => $"scoop update {name}"));
        var failedAppNames = new List<string>();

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

                if (globalIdleApps.Length > 0 && commandExecutor is not null)
                {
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
                        var argsRes = ScoopCommandBuilder.BuildUpdateArgs(globalName, global: true);
                        if (!argsRes.TryGetSuccess(out var args))
                        {
                            failedAppNames.Add(globalName);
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
                            safeUpdatedApps.Add(globalName);
                        }
                        else
                        {
                            failedAppNames.Add(globalName);
                        }
                    }
                }

                return WinRackResult.Ok();
            },
            cancellationToken).ConfigureAwait(false);

        if (taskOutcome.TryGetFailure(out var taskFailure))
        {
            await uiDispatcher.EnqueueAsync(() => setError(errorCodeLocalizer.FormatFailure(taskFailure)))
                .ConfigureAwait(false);
        }
        else if (failedAppNames.Count > 0)
        {
            var failedList = string.Join(", ", failedAppNames);
            var partialMessage = errorCodeLocalizer.Localization.FormatOrFallback(
                "Apps_IdleBatchPartialFailure",
                $"Some idle apps failed to update: {failedList}.",
                failedList);
            await uiDispatcher.EnqueueAsync(() => setError(partialMessage)).ConfigureAwait(false);
        }

        return safeUpdatedApps;
    }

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
