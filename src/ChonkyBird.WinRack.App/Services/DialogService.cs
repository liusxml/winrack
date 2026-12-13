using System.Diagnostics;
using System.Runtime.InteropServices;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Presents serialized WinUI 3 <see cref="ContentDialog"/> confirmations and delegates folder picking
/// onto the attached UI window.
/// </summary>
public sealed class DialogService : IDialogService, IDisposable
{
    private readonly IFilePickerService _filePickerService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ILocalizationService _localizationService;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private readonly Lock _activeDialogSync = new();

    private CancellationTokenSource? _activeDialogDismissCts;
    private Window? _hostWindow;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="DialogService"/>.
    /// </summary>
    /// <param name="filePickerService">Native Windows folder/file picker service.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="localizationService">Host localization lookup service.</param>
    public DialogService(
        IFilePickerService filePickerService,
        IUiDispatcher uiDispatcher,
        ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentNullException.ThrowIfNull(localizationService);

        _filePickerService = filePickerService;
        _uiDispatcher = uiDispatcher;
        _localizationService = localizationService;
    }

    /// <summary>
    /// Attaches the host window providing <see cref="UIElement.XamlRoot"/> and theme context for dialogs.
    /// </summary>
    /// <param name="window">Host desktop window.</param>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _hostWindow = window;
    }

    /// <inheritdoc />
    public Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        CancellationToken cancellationToken = default)
        => ShowConfirmationAsync(title, message, primaryActionText: null, closeActionText: null, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        string? primaryActionText,
        string? closeActionText,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _dialogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ShowOnUiThreadAsync(
                () =>
                {
                    var confirmText = string.IsNullOrWhiteSpace(primaryActionText)
                        ? _localizationService.GetStringOrFallback("Common_Confirm", "Confirm")
                        : primaryActionText;
                    var cancelText = string.IsNullOrWhiteSpace(closeActionText)
                        ? _localizationService.GetStringOrFallback("Common_Cancel", "Cancel")
                        : closeActionText;
                    return new ConfirmActionDialog(title, message, confirmText, cancelText);
                },
                static result => result == ContentDialogResult.Primary,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
        => _filePickerService.PickFolderAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<TResult?> ShowCustomDialogAsync<TResult>(
        object dialogViewModel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogViewModel);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _dialogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var dismissCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dismissCts.Token);
        SetActiveDialogDismissCts(dismissCts);
        try
        {
            if (dialogViewModel is ProfileWriteConfirmDialogViewModel profileConfirmVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new ProfileWriteConfirmDialog(profileConfirmVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    linkedCts.Token).ConfigureAwait(false);
            }

            if (dialogViewModel is WtSettingsSnippetDialogViewModel wtSnippetVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new WtSettingsSnippetDialog(wtSnippetVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    linkedCts.Token).ConfigureAwait(false);
            }

            if (dialogViewModel is VfoxMigrateDialogViewModel vfoxMigrateVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new VfoxMigrateDialog(vfoxMigrateVm, _localizationService),
                    static result =>
                    {
                        var decision = result switch
                        {
                            ContentDialogResult.Primary => VfoxStorageChangeDecision.MigrateWithVfox,
                            ContentDialogResult.Secondary => VfoxStorageChangeDecision.UpdateConfigOnly,
                            _ => VfoxStorageChangeDecision.Cancel,
                        };
                        return decision is TResult typed ? typed : default;
                    },
                    linkedCts.Token).ConfigureAwait(false);
            }

            if (dialogViewModel is RunningAppsUpdateDialogViewModel runningUpdateVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new RunningAppsUpdateDialog(runningUpdateVm, _localizationService),
                    _ => runningUpdateVm.AnyAppUpdated is TResult typed ? typed : default,
                    linkedCts.Token).ConfigureAwait(false);
            }

            if (dialogViewModel is SelfUpdateDialogViewModel selfUpdateVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new SelfUpdateDialog(selfUpdateVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    linkedCts.Token).ConfigureAwait(false);
            }

            if (dialogViewModel is not ContentDialog customDialog)
            {
                return default;
            }

            return await ShowOnUiThreadAsync(
                () => customDialog,
                static result => result is TResult typed ? typed : default,
                linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            ClearActiveDialogDismissCts(dismissCts);
            _dialogGate.Release();
        }
    }

    /// <summary>
    /// Presents a custom modal <see cref="ContentDialog"/> strictly serialized behind the host dialog gate.
    /// </summary>
    /// <param name="dialogFactory">Factory invoked on the UI thread to construct the dialog instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user action result returned by WinUI <see cref="ContentDialog.ShowAsync()"/>.</returns>
    internal Task<ContentDialogResult> ShowContentDialogAsync(
        Func<ContentDialog> dialogFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogFactory);
        return ShowContentDialogAsync(_ => dialogFactory(), cancellationToken);
    }

    /// <summary>
    /// Presents a custom modal <see cref="ContentDialog"/> strictly serialized behind the host dialog gate,
    /// passing a dismissal token that signals when the host window needs the dialog to yield immediately.
    /// </summary>
    /// <param name="dialogFactory">Factory invoked on the UI thread with the active dismissal token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user action result returned by WinUI <see cref="ContentDialog.ShowAsync()"/>.</returns>
    internal async Task<ContentDialogResult> ShowContentDialogAsync(
        Func<CancellationToken, ContentDialog> dialogFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogFactory);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _dialogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var dismissCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dismissCts.Token);
        SetActiveDialogDismissCts(dismissCts);
        try
        {
            return await ShowOnUiThreadAsync(
                () => dialogFactory(linkedCts.Token),
                static result => result,
                linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            ClearActiveDialogDismissCts(dismissCts);
            _dialogGate.Release();
        }
    }

    /// <summary>
    /// Requests dismissal of the currently displayed non-shutdown modal dialog so an urgent window-close
    /// confirmation can acquire the dialog gate immediately without waiting for in-flight submissions.
    /// </summary>
    internal void DismissActiveDialog()
    {
        CancellationTokenSource? dismissCts;
        lock (_activeDialogSync)
        {
            dismissCts = _activeDialogDismissCts;
        }

        if (dismissCts is null)
        {
            return;
        }

        try
        {
            dismissCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Dialog already completed and cleaned up its dismissal token.
        }
    }

    /// <summary>
    /// Awaits an in-dialog submission task while yielding immediately if the host requests dialog dismissal,
    /// without cancelling the underlying background write task.
    /// </summary>
    /// <param name="operationTask">In-flight async submission task.</param>
    /// <param name="dismissToken">Host dialog dismissal token.</param>
    /// <returns>
    /// A tuple indicating whether <paramref name="operationTask"/> finished before dismissal and its boolean outcome.
    /// </returns>
    internal static async Task<(bool Completed, bool Result)> AwaitSubmissionOrDismissAsync(
        Task<bool> operationTask,
        CancellationToken dismissToken)
    {
        if (!dismissToken.CanBeCanceled)
        {
            return (true, await operationTask.ConfigureAwait(true));
        }

        var dismissSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = dismissToken.Register(
            static state =>
            {
                if (state is TaskCompletionSource tcs)
                {
                    tcs.TrySetResult();
                }
            },
            dismissSignal);

        var completedTask = await Task.WhenAny(operationTask, dismissSignal.Task).ConfigureAwait(true);
        if (ReferenceEquals(completedTask, dismissSignal.Task) && !operationTask.IsCompleted)
        {
            return (false, false);
        }

        return (true, await operationTask.ConfigureAwait(true));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dialogGate.Dispose();
    }

    private async Task<TResult> ShowOnUiThreadAsync<TResult>(
        Func<ContentDialog> dialogFactory,
        Func<ContentDialogResult, TResult> resultMapper,
        CancellationToken cancellationToken)
    {
        var window = _hostWindow ?? throw new InvalidOperationException("Dialog host window has not been attached.");
        var dialogTask = await _uiDispatcher.EnqueueAsync(() =>
        {
            var dialog = dialogFactory();
            if (window.Content is FrameworkElement rootElement)
            {
                dialog.XamlRoot = rootElement.XamlRoot;
                dialog.RequestedTheme = rootElement.ActualTheme;
            }

            if (dialog.XamlRoot is null)
            {
                throw new InvalidOperationException("Cannot present dialog before the host window XamlRoot is ready.");
            }

            return ShowDialogAsync(dialog, cancellationToken);
        }).ConfigureAwait(false);

        var dialogResult = await dialogTask.ConfigureAwait(false);
        return resultMapper(dialogResult);
    }

    private void SetActiveDialogDismissCts(CancellationTokenSource dismissCts)
    {
        lock (_activeDialogSync)
        {
            _activeDialogDismissCts = dismissCts;
        }
    }

    private void ClearActiveDialogDismissCts(CancellationTokenSource dismissCts)
    {
        lock (_activeDialogSync)
        {
            if (ReferenceEquals(_activeDialogDismissCts, dismissCts))
            {
                _activeDialogDismissCts = null;
            }
        }
    }

    private static async Task<ContentDialogResult> ShowDialogAsync(
        ContentDialog dialog,
        CancellationToken cancellationToken)
    {
        using var cancelRegistration = cancellationToken.Register(() => dialog.DispatcherQueue?.TryEnqueue(() =>
        {
            try
            {
                dialog.Hide();
            }
            catch (COMException ex)
            {
                Trace.WriteLine($"Dialog hide skipped during cancellation: {ex.HResult}");
            }
        }));
        try
        {
            return await dialog.ShowAsync();
        }
        catch (COMException ex) when (cancellationToken.IsCancellationRequested)
        {
            Trace.WriteLine($"Dialog closed due to cancellation: {ex.HResult}");
            return ContentDialogResult.None;
        }
    }
}
