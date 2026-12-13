using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages.Sdks;

/// <summary>
/// Master-detail <c>vfox</c> SDK workbench tab hosting the installed SDK rail and deferred 4-subtab cockpit.
/// </summary>
public sealed partial class SdksWorkbenchView : UserControl
{
    /// <summary>
    /// Identifies the <see cref="OverviewViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty OverviewViewModelProperty =
        DependencyProperty.Register(
            nameof(OverviewViewModel),
            typeof(SdksOverviewViewModel),
            typeof(SdksWorkbenchView),
            new PropertyMetadata(null, OnBoundViewModelChanged));

    /// <summary>
    /// Identifies the <see cref="PluginsViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty PluginsViewModelProperty =
        DependencyProperty.Register(
            nameof(PluginsViewModel),
            typeof(SdkPluginsAndVersionsViewModel),
            typeof(SdksWorkbenchView),
            new PropertyMetadata(null, OnBoundViewModelChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="SdksWorkbenchView"/> class.
    /// </summary>
    public SdksWorkbenchView()
    {
        var localization = App.CurrentInstance.Services.GetRequiredService<ILocalizationService>();
        MoreActionsTooltip = localization.GetStringOrFallback("Sdks_MoreActions_Tooltip", "More actions");
        InitializeComponent();
    }

    /// <summary>
    /// Raised when the user requests opening the Add SDK Plugin modal dialog.
    /// </summary>
    public event EventHandler? AddPluginRequested;

    /// <summary>
    /// Raised when the user requests opening the <c>.vfox.toml</c> export modal dialog.
    /// </summary>
    public event EventHandler? ExportTomlRequested;

    /// <summary>
    /// Raised when the user requests refreshing the SDK workbench inventory.
    /// </summary>
    public event EventHandler? RefreshRequested;

    /// <summary>
    /// Gets or sets the shared SDK overview ViewModel.
    /// </summary>
    public SdksOverviewViewModel? OverviewViewModel
    {
        get => (SdksOverviewViewModel?)GetValue(OverviewViewModelProperty);
        set => SetValue(OverviewViewModelProperty, value);
    }

    /// <summary>
    /// Gets or sets the shared SDK plugins and versions ViewModel.
    /// </summary>
    public SdkPluginsAndVersionsViewModel? PluginsViewModel
    {
        get => (SdkPluginsAndVersionsViewModel?)GetValue(PluginsViewModelProperty);
        set => SetValue(PluginsViewModelProperty, value);
    }

    /// <summary>
    /// Gets localized tooltip and accessible name for overflow action buttons.
    /// </summary>
    public string MoreActionsTooltip { get; }

    /// <summary>
    /// Focuses the installed SDK filter box when this tab is visible.
    /// </summary>
    public void FocusSearchBox()
        => WorkbenchSearchBox?.Focus(FocusState.Programmatic);

    private static void OnBoundViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SdksWorkbenchView view)
        {
            view.Bindings.Update();
        }
    }

    private void OnCockpitSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string ?? "Installed";
        if (tag == "Install")
        {
            _ = FindName(nameof(CockpitInstallPanel));
        }
        else if (tag == "Aliases")
        {
            _ = FindName(nameof(CockpitAliasesPanel));
        }
        else if (tag == "External")
        {
            _ = FindName(nameof(CockpitExternalPanel));
        }

        if (CockpitInstalledPanel is not null)
        {
            CockpitInstalledPanel.Visibility = tag == "Installed" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (CockpitInstallPanel is not null)
        {
            CockpitInstallPanel.Visibility = tag == "Install" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (CockpitAliasesPanel is not null)
        {
            CockpitAliasesPanel.Visibility = tag == "Aliases" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (CockpitExternalPanel is not null)
        {
            CockpitExternalPanel.Visibility = tag == "External" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnWorkbenchRefreshClick(object sender, RoutedEventArgs e)
        => RefreshRequested?.Invoke(this, EventArgs.Empty);

    private void OnOpenAddPluginDialogClick(object sender, RoutedEventArgs e)
        => AddPluginRequested?.Invoke(this, EventArgs.Empty);

    private void OnExportTomlClick(object sender, RoutedEventArgs e)
        => ExportTomlRequested?.Invoke(this, EventArgs.Empty);

    private void OnPluginsStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (PluginsViewModel is not null && args.Reason == InfoBarCloseReason.CloseButton)
        {
            PluginsViewModel.StatusMessage = null;
        }
    }

    private void OnOverviewStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (OverviewViewModel is not null && args.Reason == InfoBarCloseReason.CloseButton)
        {
            OverviewViewModel.StatusMessage = null;
        }
    }

    private void OnSelectedPluginUpdateClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel?.SelectedInstalledSdk is { } sdk &&
            PluginsViewModel.UpdatePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.UpdatePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnSelectedClearGlobalClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel?.SelectedInstalledSdk is { } sdk &&
            OverviewViewModel?.UnuseGlobalVersionCommand.CanExecute(sdk) == true)
        {
            _ = OverviewViewModel.UnuseGlobalVersionCommand.ExecuteAsync(sdk);
        }
    }

    private void OnSelectedPluginRemoveClick(object sender, RoutedEventArgs e)
    {
        if (PluginsViewModel?.SelectedInstalledSdk is { } sdk &&
            PluginsViewModel.RemovePluginCommand.CanExecute(sdk))
        {
            _ = PluginsViewModel.RemovePluginCommand.ExecuteAsync(sdk);
        }
    }

    private void OnVersionRowUseGlobalClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            OverviewViewModel?.UseGlobalVersionCommand.CanExecute(versionInfo) == true)
        {
            _ = OverviewViewModel.UseGlobalVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel?.CopyVersionPathCommand.CanExecute(versionInfo) == true)
        {
            _ = PluginsViewModel.CopyVersionPathCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowQuickAliasClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is not { } versionInfo || PluginsViewModel is null)
        {
            return;
        }

        PluginsViewModel.NewAliasTargetVersion = versionInfo.Version;
        var aliasTab = CockpitSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, "Aliases", StringComparison.Ordinal));
        if (aliasTab is not null)
        {
            CockpitSelectorBar.SelectedItem = aliasTab;
        }

        _ = FindName(nameof(CockpitAliasesPanel));
        AliasNameInputBox?.Focus(FocusState.Programmatic);
    }

    private void OnVersionRowReinstallClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel?.ReinstallVersionCommand.CanExecute(versionInfo) == true)
        {
            _ = PluginsViewModel.ReinstallVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnVersionRowUninstallClick(object sender, RoutedEventArgs e)
    {
        if (TryExtractVersionInfo(sender) is { } versionInfo &&
            PluginsViewModel?.UninstallVersionCommand.CanExecute(versionInfo) == true)
        {
            _ = PluginsViewModel.UninstallVersionCommand.ExecuteAsync(versionInfo);
        }
    }

    private void OnJumpToInstallTabClick(object sender, RoutedEventArgs e)
    {
        var installTab = CockpitSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, "Install", StringComparison.Ordinal));
        if (installTab is not null)
        {
            CockpitSelectorBar.SelectedItem = installTab;
        }
    }

    private static VfoxSdkVersionInfo? TryExtractVersionInfo(object sender)
        => sender switch
        {
            FrameworkElement { Tag: SdkInstalledVersionRowItem row } => row.VersionInfo,
            FrameworkElement { Tag: VfoxSdkVersionInfo versionInfo } => versionInfo,
            _ => null,
        };

    private void OnAvailableVersionInstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxRemoteVersionInfo remoteVersion } &&
            PluginsViewModel?.InstallSpecificVersionCommand.CanExecute(remoteVersion.Version) == true)
        {
            _ = PluginsViewModel.InstallSpecificVersionCommand.ExecuteAsync(remoteVersion.Version);
        }
    }

    private void OnManualVersionInstallClick(object sender, RoutedEventArgs e)
    {
        ManualInstallFlyout?.Hide();
        if (PluginsViewModel?.InstallVersionCommand.CanExecute(null) == true)
        {
            _ = PluginsViewModel.InstallVersionCommand.ExecuteAsync(null);
        }
    }

    private void OnAliasRowUnsetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxAliasEntry aliasEntry } &&
            PluginsViewModel?.UnsetAliasCommand.CanExecute(aliasEntry) == true)
        {
            _ = PluginsViewModel.UnsetAliasCommand.ExecuteAsync(aliasEntry);
        }
    }

    private void OnDetectedCandidateUseClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxLinkCandidate candidate } &&
            PluginsViewModel?.SelectDetectedCandidateCommand.CanExecute(candidate) == true)
        {
            PluginsViewModel.SelectDetectedCandidateCommand.Execute(candidate);
        }
    }
}
