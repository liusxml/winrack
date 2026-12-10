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
    public async Task<bool> ShowConfirmationAsync(
        string title,
        string message,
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
                    var confirmText = _localizationService.GetStringOrFallback("Common_Confirm", "Confirm");
                    var cancelText = _localizationService.GetStringOrFallback("Common_Cancel", "Cancel");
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
        try
        {
            if (dialogViewModel is ProfileWriteConfirmDialogViewModel profileConfirmVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new ProfileWriteConfirmDialog(profileConfirmVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    cancellationToken).ConfigureAwait(false);
            }

            if (dialogViewModel is WtSettingsSnippetDialogViewModel wtSnippetVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new WtSettingsSnippetDialog(wtSnippetVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    cancellationToken).ConfigureAwait(false);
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
                    cancellationToken).ConfigureAwait(false);
            }

            if (dialogViewModel is RunningAppsUpdateDialogViewModel runningUpdateVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new RunningAppsUpdateDialog(runningUpdateVm, _localizationService),
                    _ => runningUpdateVm.AnyAppUpdated is TResult typed ? typed : default,
                    cancellationToken).ConfigureAwait(false);
            }

            if (dialogViewModel is SelfUpdateDialogViewModel selfUpdateVm)
            {
                return await ShowOnUiThreadAsync(
                    () => new SelfUpdateDialog(selfUpdateVm, _localizationService),
                    static result => (result == ContentDialogResult.Primary) is TResult typed ? typed : default,
                    cancellationToken).ConfigureAwait(false);
            }

            if (dialogViewModel is not ContentDialog customDialog)
            {
                return default;
            }

            return await ShowOnUiThreadAsync(
                () => customDialog,
                static result => result is TResult typed ? typed : default,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    /// <summary>
    /// Presents a custom modal <see cref="ContentDialog"/> strictly serialized behind the host dialog gate.
    /// </summary>
    /// <param name="dialogFactory">Factory invoked on the UI thread to construct the dialog instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user action result returned by WinUI <see cref="ContentDialog.ShowAsync()"/>.</returns>
    internal async Task<ContentDialogResult> ShowContentDialogAsync(
        Func<ContentDialog> dialogFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogFactory);

        await _dialogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ShowOnUiThreadAsync(
                dialogFactory,
                static result => result,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _dialogGate.Release();
        }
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

    private static async Task<ContentDialogResult> ShowDialogAsync(
        ContentDialog dialog,
        CancellationToken cancellationToken)
    {
        using var cancelRegistration = cancellationToken.Register(() => dialog.DispatcherQueue?.TryEnqueue(dialog.Hide));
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
