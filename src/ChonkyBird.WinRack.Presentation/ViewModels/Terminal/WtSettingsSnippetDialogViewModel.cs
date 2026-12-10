using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Terminal;

/// <summary>
/// Read-only ViewModel payload for the Windows Terminal recommended <c>settings.json</c> snippet dialog.
/// WinRack never modifies Windows Terminal's <c>settings.json</c> automatically.
/// </summary>
public sealed partial class WtSettingsSnippetDialogViewModel : ObservableObject
{
    /// <summary>
    /// Official recommended read-only Windows Terminal JSON fragment configuring PowerShell 7 and Nerd Font defaults.
    /// </summary>
    public const string DefaultRecommendedJson =
        "{\n" +
        "  \"defaultProfile\": \"{574e775e-4f2a-5b96-ac1e-a2962a402336}\",\n" +
        "  \"profiles\": {\n" +
        "    \"defaults\": {\n" +
        "      \"font\": {\n" +
        "        \"face\": \"JetBrainsMono Nerd Font\",\n" +
        "        \"size\": 11\n" +
        "      },\n" +
        "      \"useAcrylic\": false,\n" +
        "      \"opacity\": 95\n" +
        "    }\n" +
        "  }\n" +
        "}";

    private readonly IClipboardService _clipboardService;
    private readonly ILocalizationService _localizationService;

    /// <summary>
    /// Initializes a new instance of the <see cref="WtSettingsSnippetDialogViewModel"/> class.
    /// </summary>
    /// <param name="clipboardService">Clipboard abstraction.</param>
    /// <param name="localizationService">Host UI localization provider.</param>
    public WtSettingsSnippetDialogViewModel(
        IClipboardService clipboardService,
        ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(clipboardService);
        ArgumentNullException.ThrowIfNull(localizationService);

        _clipboardService = clipboardService;
        _localizationService = localizationService;
        CopiedFeedback = null;
    }

    /// <summary>
    /// Gets the read-only recommended Windows Terminal <c>settings.json</c> snippet.
    /// </summary>
    public string RecommendedSnippet { get; } = DefaultRecommendedJson;

    /// <summary>
    /// Gets transient feedback displayed inside the dialog after copying the snippet.
    /// </summary>
    [ObservableProperty]
    public partial string? CopiedFeedback { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="CopiedFeedback"/> is populated.
    /// </summary>
    public bool HasCopiedFeedback => !string.IsNullOrWhiteSpace(CopiedFeedback);

    partial void OnCopiedFeedbackChanged(string? value)
    {
        _ = value;
        OnPropertyChanged(nameof(HasCopiedFeedback));
    }

    [RelayCommand]
    private void CopySnippet()
    {
        _clipboardService.SetText(RecommendedSnippet);
        CopiedFeedback = _localizationService.GetStringOrFallback(
            "Terminal_WtSnippet_Copied",
            "Copied recommended Windows Terminal settings.json snippet to clipboard.");
    }
}
