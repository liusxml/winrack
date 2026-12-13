using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages.Sdks;

/// <summary>
/// Deferred Diagnostics &amp; PATH Conflicts tab for <see cref="SdksPage"/>.
/// </summary>
public sealed partial class SdksDiagnosticsView : UserControl
{
    /// <summary>
    /// Identifies the <see cref="OverviewViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty OverviewViewModelProperty =
        DependencyProperty.Register(
            nameof(OverviewViewModel),
            typeof(SdksOverviewViewModel),
            typeof(SdksDiagnosticsView),
            new PropertyMetadata(null, OnOverviewViewModelChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="SdksDiagnosticsView"/> class.
    /// </summary>
    public SdksDiagnosticsView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets or sets the shared SDK overview and doctor ViewModel.
    /// </summary>
    public SdksOverviewViewModel? OverviewViewModel
    {
        get => (SdksOverviewViewModel?)GetValue(OverviewViewModelProperty);
        set => SetValue(OverviewViewModelProperty, value);
    }

    private static void OnOverviewViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SdksDiagnosticsView view)
        {
            view.Bindings.Update();
        }
    }

    private void OnOverviewStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (OverviewViewModel is not null && args.Reason == InfoBarCloseReason.CloseButton)
        {
            OverviewViewModel.StatusMessage = null;
        }
    }

    private void OnOverviewReinstallDriftClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxDoctorIssue issue } &&
            OverviewViewModel?.ReinstallDriftedSdkCommand.CanExecute(issue) == true)
        {
            _ = OverviewViewModel.ReinstallDriftedSdkCommand.ExecuteAsync(issue);
        }
    }

    private void OnOverviewMuteDoctorFindingClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VfoxDoctorIssue issue } &&
            OverviewViewModel?.MuteDoctorFindingForRunCommand.CanExecute(issue) == true)
        {
            _ = OverviewViewModel.MuteDoctorFindingForRunCommand.ExecuteAsync(issue);
        }
    }

    private void OnConflictActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PathShadowConflict conflict } &&
            OverviewViewModel?.OpenConflictTargetCommand.CanExecute(conflict) == true)
        {
            OverviewViewModel.OpenConflictTargetCommand.Execute(conflict);
        }
    }
}
