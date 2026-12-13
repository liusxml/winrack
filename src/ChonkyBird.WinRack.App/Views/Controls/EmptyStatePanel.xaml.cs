using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Reusable Fluent 2 empty-state block pairing an illustration or glyph with title, explanatory body copy,
/// and optional primary/secondary call-to-action buttons.
/// </summary>
public sealed partial class EmptyStatePanel : UserControl
{
    /// <summary>
    /// Identifies the <see cref="Title"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="Subtitle"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="Glyph"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="SvgUri"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SvgUriProperty = DependencyProperty.Register(
        nameof(SvgUri),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IllustrationSize"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IllustrationSizeProperty = DependencyProperty.Register(
        nameof(IllustrationSize),
        typeof(double),
        typeof(EmptyStatePanel),
        new PropertyMetadata(48.0, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="PrimaryActionText"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty PrimaryActionTextProperty = DependencyProperty.Register(
        nameof(PrimaryActionText),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="PrimaryActionCommand"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty PrimaryActionCommandProperty = DependencyProperty.Register(
        nameof(PrimaryActionCommand),
        typeof(ICommand),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="PrimaryActionAutomationId"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty PrimaryActionAutomationIdProperty = DependencyProperty.Register(
        nameof(PrimaryActionAutomationId),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="SecondaryActionText"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SecondaryActionTextProperty = DependencyProperty.Register(
        nameof(SecondaryActionText),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="SecondaryActionCommand"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SecondaryActionCommandProperty = DependencyProperty.Register(
        nameof(SecondaryActionCommand),
        typeof(ICommand),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="SecondaryActionAutomationId"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SecondaryActionAutomationIdProperty = DependencyProperty.Register(
        nameof(SecondaryActionAutomationId),
        typeof(string),
        typeof(EmptyStatePanel),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IsCompact"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(EmptyStatePanel),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    private XamlRoot? _subscribedXamlRoot;
    private string? _appliedSvgUri;
    private int _appliedRasterPx;

    /// <summary>
    /// Initializes a new instance of the <see cref="EmptyStatePanel"/> class.
    /// </summary>
    public EmptyStatePanel()
    {
        InitializeComponent();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    /// <summary>
    /// Raised when the primary call-to-action button is clicked.
    /// </summary>
    public event RoutedEventHandler? PrimaryActionClick;

    /// <summary>
    /// Raised when the secondary call-to-action button is clicked.
    /// </summary>
    public event RoutedEventHandler? SecondaryActionClick;

    /// <summary>
    /// Gets or sets the empty-state heading text.
    /// </summary>
    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>
    /// Gets or sets the supporting empty-state description.
    /// </summary>
    public string? Subtitle
    {
        get => (string?)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional Segoe Fluent Icons glyph shown when <see cref="SvgUri"/> is empty.
    /// </summary>
    public string? Glyph
    {
        get => (string?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional packaged SVG illustration URI (<c>ms-appx:///</c>).
    /// </summary>
    public string? SvgUri
    {
        get => (string?)GetValue(SvgUriProperty);
        set => SetValue(SvgUriProperty, value);
    }

    /// <summary>
    /// Gets or sets the SVG illustration width and height in DIPs.
    /// </summary>
    public double IllustrationSize
    {
        get => (double)GetValue(IllustrationSizeProperty);
        set => SetValue(IllustrationSizeProperty, value);
    }

    /// <summary>
    /// Gets or sets the primary action button text. When empty, the primary button is hidden.
    /// </summary>
    public string? PrimaryActionText
    {
        get => (string?)GetValue(PrimaryActionTextProperty);
        set => SetValue(PrimaryActionTextProperty, value);
    }

    /// <summary>
    /// Gets or sets the command invoked by the primary action button.
    /// </summary>
    public ICommand? PrimaryActionCommand
    {
        get => (ICommand?)GetValue(PrimaryActionCommandProperty);
        set => SetValue(PrimaryActionCommandProperty, value);
    }

    /// <summary>
    /// Gets or sets the UI Automation identifier for the primary action button.
    /// </summary>
    public string? PrimaryActionAutomationId
    {
        get => (string?)GetValue(PrimaryActionAutomationIdProperty);
        set => SetValue(PrimaryActionAutomationIdProperty, value);
    }

    /// <summary>
    /// Gets or sets the secondary action button text. When empty, the secondary button is hidden.
    /// </summary>
    public string? SecondaryActionText
    {
        get => (string?)GetValue(SecondaryActionTextProperty);
        set => SetValue(SecondaryActionTextProperty, value);
    }

    /// <summary>
    /// Gets or sets the command invoked by the secondary action button.
    /// </summary>
    public ICommand? SecondaryActionCommand
    {
        get => (ICommand?)GetValue(SecondaryActionCommandProperty);
        set => SetValue(SecondaryActionCommandProperty, value);
    }

    /// <summary>
    /// Gets or sets the UI Automation identifier for the secondary action button.
    /// </summary>
    public string? SecondaryActionAutomationId
    {
        get => (string?)GetValue(SecondaryActionAutomationIdProperty);
        set => SetValue(SecondaryActionAutomationIdProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether compact padding and smaller title typography are used.
    /// </summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is EmptyStatePanel panel)
        {
            panel.ApplyVisuals();
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        SvgImageSourceCache.AttachScaleListener(this, ref _subscribedXamlRoot, OnXamlRootChanged);
        ApplyVisuals();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
        => SvgImageSourceCache.DetachScaleListener(ref _subscribedXamlRoot, OnXamlRootChanged);

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(SvgUri))
        {
            ApplyIllustration();
        }
    }

    private void ApplyVisuals()
    {
        RootPanel.Padding = IsCompact ? new Thickness(16) : new Thickness(24);

        var titleStyleKey = IsCompact ? "BodyStrongTextBlockStyle" : "SubtitleTextBlockStyle";
        if (Application.Current.Resources.TryGetValue(titleStyleKey, out var styleObj) && styleObj is Style titleStyle)
        {
            TitleTextBlock.Style = titleStyle;
        }

        TitleTextBlock.Text = Title ?? string.Empty;
        TitleTextBlock.Visibility = string.IsNullOrWhiteSpace(Title) ? Visibility.Collapsed : Visibility.Visible;

        SubtitleTextBlock.Text = Subtitle ?? string.Empty;
        SubtitleTextBlock.Visibility = string.IsNullOrWhiteSpace(Subtitle) ? Visibility.Collapsed : Visibility.Visible;

        ApplyIllustration();

        var hasPrimary = !string.IsNullOrWhiteSpace(PrimaryActionText);
        PrimaryActionButton.Content = PrimaryActionText;
        PrimaryActionButton.Command = PrimaryActionCommand;
        PrimaryActionButton.Visibility = hasPrimary ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(PrimaryActionAutomationId))
        {
            AutomationProperties.SetAutomationId(PrimaryActionButton, PrimaryActionAutomationId);
        }

        var hasSecondary = !string.IsNullOrWhiteSpace(SecondaryActionText);
        SecondaryActionButton.Content = SecondaryActionText;
        SecondaryActionButton.Command = SecondaryActionCommand;
        SecondaryActionButton.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(SecondaryActionAutomationId))
        {
            AutomationProperties.SetAutomationId(SecondaryActionButton, SecondaryActionAutomationId);
        }

        ActionsPanel.Visibility = hasPrimary || hasSecondary ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyIllustration()
    {
        var size = Math.Max(24.0, IllustrationSize);
        if (!string.IsNullOrWhiteSpace(SvgUri))
        {
            IllustrationImage.Width = size;
            IllustrationImage.Height = size;
            var rasterPx = SvgImageSourceCache.ComputeRasterPixelSize(size, XamlRoot?.RasterizationScale ?? 1.0);
            if (!string.Equals(_appliedSvgUri, SvgUri, StringComparison.Ordinal) || _appliedRasterPx != rasterPx)
            {
                var source = SvgImageSourceCache.GetOrCreate(SvgUri, rasterPx);
                IllustrationImage.Source = source;
                _appliedSvgUri = source is not null ? SvgUri : null;
                _appliedRasterPx = source is not null ? rasterPx : 0;
            }

            IllustrationImage.Visibility = IllustrationImage.Source is not null ? Visibility.Visible : Visibility.Collapsed;
            IllustrationGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        _appliedSvgUri = null;
        _appliedRasterPx = 0;
        IllustrationImage.Source = null;
        IllustrationImage.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(Glyph))
        {
            IllustrationGlyph.Glyph = Glyph;
            IllustrationGlyph.Visibility = Visibility.Visible;
        }
        else
        {
            IllustrationGlyph.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e)
        => PrimaryActionClick?.Invoke(this, e);

    private void OnSecondaryActionClick(object sender, RoutedEventArgs e)
        => SecondaryActionClick?.Invoke(this, e);
}
