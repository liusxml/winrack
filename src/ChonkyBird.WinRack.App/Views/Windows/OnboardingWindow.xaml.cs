using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinUIEx;

namespace ChonkyBird.WinRack.App.Views.Windows;

/// <summary>
/// Cold-start onboarding wizard window running the 4-step environment bootstrap without hiding
/// elevation notices, legacy <c>vfox</c> warnings, or skip controls.
/// </summary>
public sealed partial class OnboardingWindow : Window
{
    private const double MinWindowWidthDip = 680.0;
    private const double MinWindowHeightDip = 560.0;
    private const double DefaultWindowWidthDip = 780.0;
    private const double DefaultWindowHeightDip = 700.0;

    /// <summary>
    /// Initializes a new instance of the <see cref="OnboardingWindow"/> class.
    /// </summary>
    /// <param name="viewModel">Onboarding ViewModel resolved from DI.</param>
    /// <param name="localizationService">Localized UI string provider.</param>
    public OnboardingWindow(
        OnboardingViewModel viewModel,
        ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(localizationService);

        ViewModel = viewModel;
        InitializeComponent();

        Title = localizationService.GetStringOrFallback("Onboarding_WindowTitle", "WinRack Environment Setup");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(OnboardingTitleBar);
        AppIconService.ApplyWindowIcon(this);

        ConfigureWindowPlacement();

        ViewModel.CloseRequested += OnViewModelCloseRequested;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// Gets the cold-start onboarding ViewModel backing this window.
    /// </summary>
    public OnboardingViewModel ViewModel { get; }

    private void ConfigureWindowPlacement()
    {
        var scale = Math.Max(this.GetDpiForWindow() / 96.0, 1.0);
        var minWidth = (int)Math.Ceiling(MinWindowWidthDip * scale);
        var minHeight = (int)Math.Ceiling(MinWindowHeightDip * scale);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = minWidth;
            presenter.PreferredMinimumHeight = minHeight;
        }

        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var defaultWidth = (int)Math.Ceiling(DefaultWindowWidthDip * scale);
        var defaultHeight = (int)Math.Ceiling(DefaultWindowHeightDip * scale);
        var clampedWidth = Math.Clamp(defaultWidth, Math.Min(minWidth, workArea.Width), workArea.Width);
        var clampedHeight = Math.Clamp(defaultHeight, Math.Min(minHeight, workArea.Height), workArea.Height);
        var centeredX = workArea.X + Math.Max(0, (workArea.Width - clampedWidth) / 2);
        var centeredY = workArea.Y + Math.Max(0, (workArea.Height - clampedHeight) / 2);

        AppWindow.MoveAndResize(new RectInt32(centeredX, centeredY, clampedWidth, clampedHeight));
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
        => Close();

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        ViewModel.CloseRequested -= OnViewModelCloseRequested;
        Closed -= OnWindowClosed;
        ViewModel.Dispose();
    }
}
