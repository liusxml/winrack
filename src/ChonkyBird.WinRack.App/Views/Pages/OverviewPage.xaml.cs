using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.App.Views.Dialogs;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Strictly offline-first workstation Overview cockpit displaying terminal readiness, KPI metrics,
/// global SDK quick switching (<c>vfox use -g</c>), updatable Scoop applications, and cross-domain health todos.
/// </summary>
public sealed partial class OverviewPage : Page, IRefreshablePage
{
    private readonly IServiceScope _serviceScope;
    private readonly DialogService _dialogService;
    private readonly ILocalizationService _localization;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverviewPage"/> class.
    /// </summary>
    public OverviewPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<OverviewViewModel>();
        _dialogService = _serviceScope.ServiceProvider.GetRequiredService<DialogService>();
        _localization = _serviceScope.ServiceProvider.GetRequiredService<ILocalizationService>();

        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the backing Overview ViewModel.
    /// </summary>
    public OverviewViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.RefreshCommand.CanExecute(null)
            ? ViewModel.RefreshCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.LoadCommand.Cancel();
            ViewModel.RefreshCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnAttentionActionClick(object sender, RoutedEventArgs e)
    {
        if (!_disposed && sender is FrameworkElement { Tag: OverviewAttentionItem item })
        {
            ViewModel.InvokeAttentionItemCommand.Execute(item);
        }
    }

    private void OnSdkNameClick(object sender, RoutedEventArgs e)
    {
        if (!_disposed && sender is FrameworkElement { Tag: string sdkName })
        {
            ViewModel.OpenSdkByNameCommand.Execute(sdkName);
        }
    }

    private async void OnSdkVersionComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_disposed ||
            sender is not ComboBox { Tag: OverviewSdkQuickSwitchItem item, SelectedItem: OverviewSdkVersionOption option } combo)
        {
            return;
        }

        if (string.Equals(option.VersionValue, item.ActiveGlobalVersion, StringComparison.Ordinal))
        {
            return;
        }

        var request = new OverviewSdkSwitchRequest(item.SdkName, option.VersionValue);
        if (!ViewModel.SwitchGlobalSdkVersionCommand.CanExecute(request))
        {
            combo.SelectedItem = item.SelectedOption;
            return;
        }

        await ViewModel.SwitchGlobalSdkVersionCommand.ExecuteAsync(request).ConfigureAwait(true);

        if (!_disposed &&
            ReferenceEquals(combo.Tag, item) &&
            !ReferenceEquals(combo.SelectedItem, item.SelectedOption))
        {
            combo.SelectedItem = item.SelectedOption;
        }
    }

    private void OnUpdateSingleAppClick(object sender, RoutedEventArgs e)
    {
        if (!_disposed &&
            sender is FrameworkElement { Tag: ScoopInstalledApp app } &&
            ViewModel.UpdateSingleAppCommand.CanExecute(app))
        {
            _ = ViewModel.UpdateSingleAppCommand.ExecuteAsync(app);
        }
    }

    private void OnExportTomlClick(object sender, RoutedEventArgs e)
        => _ = PresentExportTomlDialogAsync();

    private async Task PresentExportTomlDialogAsync()
    {
        if (_disposed)
        {
            return;
        }

        using var dialogViewModel = ViewModel.CreateExportTomlDialogViewModel();
        if (dialogViewModel is null)
        {
            return;
        }

        var result = await _dialogService.ShowContentDialogAsync(
            () => new ExportVfoxTomlDialog(dialogViewModel, _localization)).ConfigureAwait(true);
        if (!_disposed && result == ContentDialogResult.Primary && dialogViewModel.LastResult is { } exported)
        {
            ViewModel.ReportExportSuccess(exported);
        }
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            ViewModel.StatusMessage = null;
        }
    }
}
