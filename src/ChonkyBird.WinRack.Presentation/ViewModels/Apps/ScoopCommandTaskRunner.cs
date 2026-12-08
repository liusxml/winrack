using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

internal static class ScoopCommandTaskRunner
{
    public static async ValueTask<WinRackResult<WinRackSettings>> LoadActiveSettingsAsync(
        WinRackSettingsStore settingsStore,
        CancellationToken cancellationToken)
    {
        var loadResult = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loadResult.TryGetSuccess(out var loaded))
        {
            loadResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<WinRackSettings>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(loaded.Settings);
    }

    public static async Task<WinRackResult<ScoopWorkspaceSnapshot>> RefreshWorkspaceWithSettingsAsync(
        ScoopWorkspaceStore workspaceStore,
        WinRackSettingsStore settingsStore,
        bool forceRefreshCatalog,
        CancellationToken cancellationToken)
    {
        var settingsResult = await LoadActiveSettingsAsync(settingsStore, cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<ScoopWorkspaceSnapshot>(failure.Code, failure.Detail, failure.Parameters);
        }

        var snapshot = await workspaceStore.RefreshAsync(settings, forceRefreshCatalog, cancellationToken)
            .ConfigureAwait(false);
        return WinRackResult.Ok(snapshot);
    }

    public static async Task RefreshAsync(
        ScoopWorkspaceStore workspaceStore,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        bool forceRefreshCatalog,
        Action<bool> setLoading,
        Action<string?> setError,
        Action<ScoopWorkspaceSnapshot> applySnapshot,
        CancellationToken cancellationToken)
    {
        await uiDispatcher.EnqueueAsync(() =>
        {
            setLoading(true);
            setError(null);
        }).ConfigureAwait(false);

        try
        {
            var refreshResult = await RefreshWorkspaceWithSettingsAsync(
                workspaceStore,
                settingsStore,
                forceRefreshCatalog,
                cancellationToken).ConfigureAwait(false);
            await uiDispatcher.EnqueueAsync(() =>
            {
                if (refreshResult.TryGetSuccess(out var snapshot))
                {
                    applySnapshot(snapshot);
                }
                else if (refreshResult.TryGetFailure(out var failure))
                {
                    setError(errorCodeLocalizer.FormatFailure(failure));
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly by user navigation or close.
        }
        finally
        {
            await uiDispatcher.EnqueueAsync(() => setLoading(false)).ConfigureAwait(false);
        }
    }

    public static async Task<bool> ExecuteWriteAndRefreshAsync(
        TaskDrawerViewModel taskDrawer,
        IScoopCommandExecutor commandExecutor,
        ScoopWorkspaceStore workspaceStore,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        string taskTitle,
        WinRackResult<IReadOnlyList<string>> argsResult,
        bool refreshAfterSuccess,
        bool forceRefreshCatalog,
        Func<bool> isDisposed,
        Action<string?> setError,
        Action<ScoopWorkspaceSnapshot> applySnapshot,
        CancellationToken cancellationToken)
    {
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await uiDispatcher.EnqueueAsync(() => setError(errorCodeLocalizer.FormatFailure(argsFailure)))
                .ConfigureAwait(false);
            return false;
        }

        await uiDispatcher.EnqueueAsync(() => setError(null)).ConfigureAwait(false);

        var outcome = await RunWriteAsync(
            taskDrawer,
            commandExecutor,
            settingsStore,
            taskTitle,
            args,
            cancellationToken).ConfigureAwait(false);
        if (outcome.TryGetFailure(out var taskFailure))
        {
            await uiDispatcher.EnqueueAsync(() => setError(errorCodeLocalizer.FormatFailure(taskFailure)))
                .ConfigureAwait(false);
            return false;
        }

        if (refreshAfterSuccess && !isDisposed())
        {
            var refreshResult = await RefreshWorkspaceWithSettingsAsync(
                workspaceStore,
                settingsStore,
                forceRefreshCatalog,
                cancellationToken).ConfigureAwait(false);
            await uiDispatcher.EnqueueAsync(() =>
            {
                if (refreshResult.TryGetSuccess(out var refreshed))
                {
                    applySnapshot(refreshed);
                }
                else if (refreshResult.TryGetFailure(out var refreshFailure))
                {
                    setError(errorCodeLocalizer.FormatFailure(refreshFailure));
                }
            }).ConfigureAwait(false);
        }

        return true;
    }

    public static void DispatchSnapshotIfAlive(
        IUiDispatcher uiDispatcher,
        Func<bool> isDisposed,
        Action<ScoopWorkspaceSnapshot> applySnapshot,
        ScoopWorkspaceSnapshot snapshot)
    {
        if (isDisposed())
        {
            return;
        }

        _ = uiDispatcher.EnqueueAsync(() =>
        {
            if (!isDisposed())
            {
                applySnapshot(snapshot);
            }
        });
    }

    public static Task<WinRackResult> RunWriteAsync(
        TaskDrawerViewModel taskDrawer,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        string title,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
        => taskDrawer.RunTaskAsync(
            title,
            async (onLine, ct) =>
            {
                var settingsResult = await LoadActiveSettingsAsync(settingsStore, ct).ConfigureAwait(false);
                if (!settingsResult.TryGetSuccess(out var settings))
                {
                    settingsResult.TryGetFailure(out var settingsFailure);
                    return WinRackResult.Fail(settingsFailure.Code, settingsFailure.Detail, settingsFailure.Parameters);
                }

                var execResult = await commandExecutor.ExecuteAsync(
                    args,
                    new ScoopCommandExecutionOptions
                    {
                        IsWriteOperation = true,
                        Settings = settings,
                        OnOutputLine = onLine,
                    },
                    ct).ConfigureAwait(false);
                if (!execResult.TryGetSuccess(out var completed))
                {
                    execResult.TryGetFailure(out var failure);
                    return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
                }

                return completed.ExitCode == 0
                    ? WinRackResult.Ok()
                    : WinRackResult.Fail(WinRackErrorCode.GeneralError, $"ExitCode={completed.ExitCode}");
            },
            cancellationToken);
}
