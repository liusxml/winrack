using System.Globalization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Embedded four-step per-software initialization wizard hosted directly inside <c>MainWindow</c>,
/// unifying cold-start onboarding and Settings re-run flows on a single window shell.
/// </summary>
public sealed partial class OnboardingPage : Page, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="OnboardingPage"/> class.
    /// </summary>
    public OnboardingPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<OnboardingViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient onboarding wizard ViewModel backing this page.
    /// </summary>
    public OnboardingViewModel ViewModel { get; }

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ApplyNavigationParameter(e.Parameter);
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is OnboardingNavigationRequest request)
        {
            ViewModel.ApplyNavigationRequest(request);
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            _ = ViewModel.LoadInitialStateAsync();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            _serviceScope.Dispose();
        }
    }

    private void OnStepPillClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string rawStep } &&
            int.TryParse(rawStep, NumberStyles.Integer, CultureInfo.InvariantCulture, out var step) &&
            ViewModel.GoToStepCommand.CanExecute(step))
        {
            ViewModel.GoToStepCommand.Execute(step);
        }
    }
}
