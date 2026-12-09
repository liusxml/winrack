using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

internal sealed record VfoxDrawerRunOutcome(
    bool Succeeded,
    VfoxCommandResult? CommandResult);

internal static class VfoxTaskExecutionHelper
{
    public static CancellationTokenSource ReplaceCts(
        Lock syncLock,
        ref CancellationTokenSource? slot,
        ref bool disposed,
        CancellationToken externalToken)
    {
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        CancellationTokenSource? previous;

        lock (syncLock)
        {
            ObjectDisposedException.ThrowIf(disposed, nameof(VfoxTaskExecutionHelper));
            previous = slot;
            slot = nextCts;
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore race with concurrent command completion disposing the prior CTS.
            }

            previous.Dispose();
        }

        return nextCts;
    }

    public static void DisposeCtsSlot(Lock syncLock, ref CancellationTokenSource? slot)
    {
        CancellationTokenSource? active;
        lock (syncLock)
        {
            active = slot;
            slot = null;
        }

        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore race if already disposed by finishing operation.
        }

        active.Dispose();
    }

    public static async Task<VfoxDrawerRunOutcome> RunDrawerCommandAsync(
        TaskDrawerViewModel taskDrawer,
        string taskTitle,
        Func<Action<ProcessOutputLine>, CancellationToken, ValueTask<WinRackResult<VfoxCommandResult>>> operation,
        Func<bool> isDisposed,
        Action<string?> setError,
        IUiDispatcher uiDispatcher,
        ErrorCodeLocalizer errorCodeLocalizer,
        CancellationToken cancellationToken)
    {
        VfoxCommandResult? capturedCommandResult = null;
        var result = await taskDrawer.RunTaskAsync(
            taskTitle,
            async (onLine, ct) =>
            {
                var outcome = await operation(onLine, ct).ConfigureAwait(false);
                if (outcome.TryGetSuccess(out var cmd))
                {
                    capturedCommandResult = cmd;
                    return WinRackResult.Ok();
                }

                outcome.TryGetFailure(out var failure);
                return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
            },
            cancellationToken).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            return new VfoxDrawerRunOutcome(true, capturedCommandResult);
        }

        result.TryGetFailure(out var taskFailure);
        await uiDispatcher.EnqueueAsync(() =>
        {
            if (!isDisposed())
            {
                setError(errorCodeLocalizer.FormatFailure(taskFailure));
            }
        }).ConfigureAwait(false);
        return new VfoxDrawerRunOutcome(false, capturedCommandResult);
    }

    public static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
