using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

internal sealed record ScoopRootExpectation(
    IScoopPathResolver PathResolver,
    ScoopScope TargetScope,
    string ExpectedRoot);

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
                    if (ReferenceEquals(snapshot, workspaceStore.CurrentSnapshot))
                    {
                        applySnapshot(snapshot);
                    }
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
        CancellationToken cancellationToken,
        ScoopRootExpectation? rootExpectation = null)
    {
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await uiDispatcher.EnqueueAsync(() => setError(errorCodeLocalizer.FormatFailure(argsFailure)))
                .ConfigureAwait(false);
            return false;
        }

        return await ExecuteWriteSequenceAndRefreshAsync(
            taskDrawer,
            commandExecutor,
            workspaceStore,
            settingsStore,
            uiDispatcher,
            errorCodeLocalizer,
            taskTitle,
            [args],
            refreshAfterSuccess,
            forceRefreshCatalog,
            isDisposed,
            setError,
            applySnapshot,
            cancellationToken,
            rootExpectation).ConfigureAwait(false);
    }

    public static async Task<bool> ExecuteWriteSequenceAndRefreshAsync(
        TaskDrawerViewModel taskDrawer,
        IScoopCommandExecutor commandExecutor,
        ScoopWorkspaceStore workspaceStore,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        string taskTitle,
        IReadOnlyList<IReadOnlyList<string>> commandSequence,
        bool refreshAfterSuccess,
        bool forceRefreshCatalog,
        Func<bool> isDisposed,
        Action<string?> setError,
        Action<ScoopWorkspaceSnapshot> applySnapshot,
        CancellationToken cancellationToken,
        ScoopRootExpectation? rootExpectation = null)
    {
        await uiDispatcher.EnqueueAsync(() => setError(null)).ConfigureAwait(false);

        var rootMismatchDetected = false;
        var outcome = await RunWriteSequenceAsync(
            taskDrawer,
            commandExecutor,
            settingsStore,
            taskTitle,
            commandSequence,
            rootExpectation,
            () => rootMismatchDetected = true,
            cancellationToken).ConfigureAwait(false);

        if (outcome.TryGetFailure(out var taskFailure))
        {
            if (rootMismatchDetected)
            {
                await TryRefreshAfterRootMismatchAsync(
                    workspaceStore,
                    settingsStore,
                    uiDispatcher,
                    isDisposed,
                    applySnapshot,
                    cancellationToken).ConfigureAwait(false);
            }

            await uiDispatcher.EnqueueAsync(() =>
            {
                if (!isDisposed())
                {
                    setError(errorCodeLocalizer.FormatFailure(taskFailure));
                }
            }).ConfigureAwait(false);
            return false;
        }

        if (refreshAfterSuccess)
        {
            try
            {
                var refreshResult = await RefreshWorkspaceWithSettingsAsync(
                    workspaceStore,
                    settingsStore,
                    forceRefreshCatalog,
                    cancellationToken).ConfigureAwait(false);

                await uiDispatcher.EnqueueAsync(() =>
                {
                    if (isDisposed())
                    {
                        return;
                    }

                    if (refreshResult.TryGetSuccess(out var refreshed))
                    {
                        if (ReferenceEquals(refreshed, workspaceStore.CurrentSnapshot))
                        {
                            applySnapshot(refreshed);
                        }
                    }
                    else if (refreshResult.TryGetFailure(out var refreshFailure))
                    {
                        setError(errorCodeLocalizer.FormatFailure(refreshFailure));
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Preserve success return for an already-completed write if the follow-up refresh is cancelled.
            }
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
        => RunWriteSequenceAsync(
            taskDrawer,
            commandExecutor,
            settingsStore,
            title,
            [args],
            rootExpectation: null,
            onRootMismatch: null,
            cancellationToken);

    private static Task<WinRackResult> RunWriteSequenceAsync(
        TaskDrawerViewModel taskDrawer,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        string title,
        IReadOnlyList<IReadOnlyList<string>> commandSequence,
        ScoopRootExpectation? rootExpectation,
        Action? onRootMismatch,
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

                if (!TryValidateExpectedRoot(rootExpectation, settings, out var rootFailure, out var mismatchDetected))
                {
                    if (mismatchDetected)
                    {
                        onRootMismatch?.Invoke();
                    }

                    return WinRackResult.Fail(
                        rootFailure.Code,
                        rootFailure.Detail,
                        rootFailure.Parameters);
                }

                foreach (var args in commandSequence)
                {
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

                    if (completed.ExitCode != 0)
                    {
                        return WinRackResult.Fail(WinRackErrorCode.GeneralError, $"ExitCode={completed.ExitCode}");
                    }
                }

                return WinRackResult.Ok();
            },
            cancellationToken);

    private static bool TryValidateExpectedRoot(
        ScoopRootExpectation? rootExpectation,
        WinRackSettings settings,
        out WinRackFailure failure,
        out bool mismatchDetected)
    {
        failure = default;
        mismatchDetected = false;
        if (rootExpectation is null)
        {
            return true;
        }

        var rootResult = rootExpectation.PathResolver.Resolve(settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            failure = rootFailure;
            return false;
        }

        var currentRaw = rootExpectation.TargetScope == ScoopScope.Global
            ? roots.GlobalRoot
            : roots.UserRoot;

        if (LocalPathGuard.TryNormalizeLocalPath(currentRaw, out var normalizedCurrent) &&
            LocalPathGuard.TryNormalizeLocalPath(rootExpectation.ExpectedRoot, out var normalizedExpected) &&
            string.Equals(normalizedCurrent, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        mismatchDetected = true;
        failure = new WinRackFailure(
            WinRackErrorCode.ValidationFailed,
            "The active Scoop root changed after this view was loaded. Refresh and retry the operation.");
        return false;
    }

    private static async Task TryRefreshAfterRootMismatchAsync(
        ScoopWorkspaceStore workspaceStore,
        WinRackSettingsStore settingsStore,
        IUiDispatcher uiDispatcher,
        Func<bool> isDisposed,
        Action<ScoopWorkspaceSnapshot> applySnapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            var refreshResult = await RefreshWorkspaceWithSettingsAsync(
                workspaceStore,
                settingsStore,
                forceRefreshCatalog: false,
                cancellationToken).ConfigureAwait(false);
            if (!refreshResult.TryGetSuccess(out var refreshed))
            {
                return;
            }

            await uiDispatcher.EnqueueAsync(() =>
            {
                if (!isDisposed() && ReferenceEquals(refreshed, workspaceStore.CurrentSnapshot))
                {
                    applySnapshot(refreshed);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation while synchronizing the UI after a stale-root rejection.
        }
    }
}
