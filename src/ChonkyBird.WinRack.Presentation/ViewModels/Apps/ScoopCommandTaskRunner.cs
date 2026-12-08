using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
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
