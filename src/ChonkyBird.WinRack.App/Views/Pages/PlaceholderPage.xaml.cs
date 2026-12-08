using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Displays a localized Phase 2–4 roadmap preview card for domains not yet implemented in Phase 1.
/// </summary>
public sealed partial class PlaceholderPage : Page
{
    private readonly ILocalizationService _localizationService;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaceholderPage"/> class.
    /// </summary>
    public PlaceholderPage()
    {
        _localizationService = App.CurrentInstance.Services.GetRequiredService<ILocalizationService>();
        InitializeComponent();
    }

    /// <summary>
    /// Gets the active placeholder ViewModel for the navigated domain.
    /// </summary>
    public PlaceholderPageViewModel? ViewModel { get; private set; }

    /// <summary>
    /// Gets the resolved Segoe Fluent icon glyph for the active placeholder domain.
    /// </summary>
    public string DomainGlyph { get; private set; } = "\uE946";

    /// <summary>
    /// Gets the localized title string displayed in the placeholder card.
    /// </summary>
    public string PageTitle => ViewModel?.Title ?? string.Empty;

    /// <summary>
    /// Gets the localized description string displayed in the placeholder card.
    /// </summary>
    public string PageDescription => ViewModel?.Description ?? string.Empty;

    /// <summary>
    /// Gets the localized target phase badge text displayed in the placeholder card.
    /// </summary>
    public string BadgeText => ViewModel?.BadgeText ?? string.Empty;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var request = e.Parameter as PlaceholderNavigationRequest
            ?? new PlaceholderNavigationRequest("Run", "Phase 2");
        var phaseKey = request.TargetPhaseLabel switch
        {
            "Phase 2" => "Placeholder_Phase_2",
            "Phase 3" => "Placeholder_Phase_3",
            "Phase 4" => "Placeholder_Phase_4",
            _ => string.Empty,
        };
        var localizedPhaseLabel = string.IsNullOrEmpty(phaseKey)
            ? request.TargetPhaseLabel
            : _localizationService.GetStringOrFallback(phaseKey, request.TargetPhaseLabel);

        ViewModel = new PlaceholderPageViewModel(
            request.FeatureDomainKey,
            localizedPhaseLabel,
            _localizationService);

        DomainGlyph = request.FeatureDomainKey switch
        {
            "Run" => "\uE768",
            "Sdks" => "\uE943",
            "AiCli" => "\uE756",
            _ => "\uE946",
        };

        Bindings.Update();
    }
}
