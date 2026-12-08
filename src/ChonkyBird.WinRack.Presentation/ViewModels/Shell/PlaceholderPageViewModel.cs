using ChonkyBird.WinRack.Presentation.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Shell;

/// <summary>
/// ViewModel presenting localized placeholder information for upcoming Phase 2–4 navigation domains.
/// </summary>
public sealed partial class PlaceholderPageViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new <see cref="PlaceholderPageViewModel"/>.
    /// </summary>
    /// <param name="featureDomainKey">Feature domain identifier (for example <c>Sdks</c>, <c>Run</c>, or <c>AiCli</c>).</param>
    /// <param name="targetPhaseLabel">Target roadmap phase label (for example <c>Phase 2</c>).</param>
    /// <param name="localizationService">Host UI localization provider.</param>
    public PlaceholderPageViewModel(
        string featureDomainKey,
        string targetPhaseLabel,
        ILocalizationService localizationService)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureDomainKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPhaseLabel);
        ArgumentNullException.ThrowIfNull(localizationService);

        FeatureDomainKey = featureDomainKey;
        TargetPhaseLabel = targetPhaseLabel;

        Title = localizationService.GetStringOrFallback($"Placeholder_{featureDomainKey}_Title", featureDomainKey);
        Description = localizationService.GetStringOrFallback(
            $"Placeholder_{featureDomainKey}_Description",
            $"{featureDomainKey} management will arrive in {targetPhaseLabel}.");
        BadgeText = localizationService.FormatOrFallback("Placeholder_BadgeFormat", targetPhaseLabel, targetPhaseLabel);
    }

    /// <summary>
    /// Gets the domain key represented by this placeholder.
    /// </summary>
    public string FeatureDomainKey { get; }

    /// <summary>
    /// Gets the target phase label string.
    /// </summary>
    public string TargetPhaseLabel { get; }

    /// <summary>
    /// Gets the localized page title.
    /// </summary>
    [ObservableProperty]
    public partial string Title { get; set; }

    /// <summary>
    /// Gets the localized feature availability description.
    /// </summary>
    [ObservableProperty]
    public partial string Description { get; set; }

    /// <summary>
    /// Gets the localized roadmap badge text.
    /// </summary>
    [ObservableProperty]
    public partial string BadgeText { get; set; }
}
