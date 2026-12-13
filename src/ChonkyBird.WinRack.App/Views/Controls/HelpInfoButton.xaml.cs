using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Compact Fluent 2 knowledge-base icon button (<c>ⓘ</c>) that reveals contextual guidance inside a lightweight
/// <see cref="Flyout"/> while keeping primary pages focused on actions and status.
/// </summary>
public sealed partial class HelpInfoButton : UserControl
{
    /// <summary>
    /// Identifies the <see cref="TitleKey"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TitleKeyProperty = DependencyProperty.Register(
        nameof(TitleKey),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="BodyKey"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty BodyKeyProperty = DependencyProperty.Register(
        nameof(BodyKey),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="TooltipKey"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TooltipKeyProperty = DependencyProperty.Register(
        nameof(TooltipKey),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata("Common_HelpInfoTooltip", OnContentPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="HelpTitle"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HelpTitleProperty = DependencyProperty.Register(
        nameof(HelpTitle),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="HelpBody"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HelpBodyProperty = DependencyProperty.Register(
        nameof(HelpBody),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="HelpAutomationId"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HelpAutomationIdProperty = DependencyProperty.Register(
        nameof(HelpAutomationId),
        typeof(string),
        typeof(HelpInfoButton),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    private ILocalizationService? _localization;

    /// <summary>
    /// Initializes a new instance of the <see cref="HelpInfoButton"/> class.
    /// </summary>
    public HelpInfoButton()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    /// <summary>
    /// Gets or sets the <c>Resources.resw</c> key for the flyout heading.
    /// </summary>
    public string TitleKey
    {
        get => (string)GetValue(TitleKeyProperty);
        set => SetValue(TitleKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets the <c>Resources.resw</c> key for the flyout body text.
    /// </summary>
    public string BodyKey
    {
        get => (string)GetValue(BodyKeyProperty);
        set => SetValue(BodyKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets the <c>Resources.resw</c> key for the button hover tooltip and fallback accessible name.
    /// </summary>
    public string TooltipKey
    {
        get => (string)GetValue(TooltipKeyProperty);
        set => SetValue(TooltipKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional direct heading override used when <see cref="TitleKey"/> is empty.
    /// </summary>
    public string HelpTitle
    {
        get => (string)GetValue(HelpTitleProperty);
        set => SetValue(HelpTitleProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional direct body override used when <see cref="BodyKey"/> is empty or dynamic text is bound.
    /// </summary>
    public string HelpBody
    {
        get => (string)GetValue(HelpBodyProperty);
        set => SetValue(HelpBodyProperty, value);
    }

    /// <summary>
    /// Gets or sets the UI Automation identifier assigned to the inner trigger button.
    /// </summary>
    public string HelpAutomationId
    {
        get => (string)GetValue(HelpAutomationIdProperty);
        set => SetValue(HelpAutomationIdProperty, value);
    }

    private static void OnContentPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HelpInfoButton { IsLoaded: true } button)
        {
            button.RefreshContent();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => RefreshContent();

    private void RefreshContent()
    {
        _localization ??= (Application.Current as App)?.Services.GetService<ILocalizationService>();

        var resolvedTitle = !string.IsNullOrWhiteSpace(HelpTitle)
            ? HelpTitle
            : ResolveKey(_localization, TitleKey, string.Empty);

        var resolvedBody = !string.IsNullOrWhiteSpace(HelpBody)
            ? HelpBody
            : ResolveKey(_localization, BodyKey, string.Empty);

        var tooltipText = ResolveKey(_localization, TooltipKey, "Learn more");
        string accessibleName;
        if (string.IsNullOrWhiteSpace(resolvedTitle))
        {
            accessibleName = tooltipText;
        }
        else if (_localization is not null)
        {
            accessibleName = _localization.FormatOrFallback(
                "Common_HelpInfoAccessibleFormat",
                $"{tooltipText}: {resolvedTitle}",
                tooltipText,
                resolvedTitle);
        }
        else
        {
            accessibleName = $"{tooltipText}: {resolvedTitle}";
        }

        TitleTextBlock.Text = resolvedTitle;
        TitleTextBlock.Visibility = string.IsNullOrWhiteSpace(resolvedTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;

        BodyTextBlock.Text = resolvedBody;
        BodyTextBlock.Visibility = string.IsNullOrWhiteSpace(resolvedBody)
            ? Visibility.Collapsed
            : Visibility.Visible;

        ToolTipService.SetToolTip(TriggerButton, tooltipText);
        AutomationProperties.SetName(TriggerButton, accessibleName);

        var automationId = !string.IsNullOrWhiteSpace(HelpAutomationId)
            ? HelpAutomationId
            : TitleKey;
        if (!string.IsNullOrWhiteSpace(automationId))
        {
            AutomationProperties.SetAutomationId(TriggerButton, automationId);
        }
    }

    private static string ResolveKey(ILocalizationService? localization, string? key, string fallback)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return fallback;
        }

        return localization is null
            ? fallback
            : localization.GetStringOrFallback(key, fallback);
    }
}
