using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Semantic visual tone applied to <see cref="StatusPill"/> across Light, Dark, and High Contrast themes.
/// </summary>
public enum StatusPillTone
{
    /// <summary>
    /// Neutral metadata or informational tag.
    /// </summary>
    Neutral,

    /// <summary>
    /// System accent emphasis tag.
    /// </summary>
    Accent,

    /// <summary>
    /// Positive healthy or installed state.
    /// </summary>
    Success,

    /// <summary>
    /// Caution, attention, or pending state.
    /// </summary>
    Warning,

    /// <summary>
    /// Error, elevated risk, or failed state.
    /// </summary>
    Danger,
}

/// <summary>
/// Reusable Fluent 2 semantic status badge with live theme-reactive background, border, and foreground brushes.
/// </summary>
public sealed partial class StatusPill : UserControl
{
    /// <summary>
    /// Identifies the <see cref="Text"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(StatusPill),
        new PropertyMetadata(string.Empty, OnContentChanged));

    /// <summary>
    /// Identifies the <see cref="Tone"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone),
        typeof(StatusPillTone),
        typeof(StatusPill),
        new PropertyMetadata(StatusPillTone.Neutral, OnToneChanged));

    /// <summary>
    /// Identifies the <see cref="IsMonospace"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsMonospaceProperty = DependencyProperty.Register(
        nameof(IsMonospace),
        typeof(bool),
        typeof(StatusPill),
        new PropertyMetadata(false, OnTypographyChanged));

    /// <summary>
    /// Identifies the <see cref="Glyph"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph),
        typeof(string),
        typeof(StatusPill),
        new PropertyMetadata(null, OnIconChanged));

    /// <summary>
    /// Identifies the <see cref="IconSvgUri"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IconSvgUriProperty = DependencyProperty.Register(
        nameof(IconSvgUri),
        typeof(string),
        typeof(StatusPill),
        new PropertyMetadata(null, OnIconChanged));

    /// <summary>
    /// Identifies the <see cref="MaxTextWidth"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty MaxTextWidthProperty = DependencyProperty.Register(
        nameof(MaxTextWidth),
        typeof(double),
        typeof(StatusPill),
        new PropertyMetadata(double.PositiveInfinity, OnContentChanged));

    private XamlRoot? _subscribedXamlRoot;
    private string? _appliedSvgUri;
    private int _appliedRasterPx;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatusPill"/> class.
    /// </summary>
    public StatusPill()
    {
        InitializeComponent();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    /// <summary>
    /// Gets or sets the pill caption text.
    /// </summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// Gets or sets the semantic tone driving background, border, and foreground theme resources.
    /// </summary>
    public StatusPillTone Tone
    {
        get => (StatusPillTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the text uses <c>MonospaceCaptionTextBlockStyle</c>.
    /// </summary>
    public bool IsMonospace
    {
        get => (bool)GetValue(IsMonospaceProperty);
        set => SetValue(IsMonospaceProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional Segoe Fluent Icons glyph displayed before <see cref="Text"/>.
    /// </summary>
    public string? Glyph
    {
        get => (string?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional packaged SVG URI (<c>ms-appx:///</c>) displayed before <see cref="Text"/>.
    /// </summary>
    public string? IconSvgUri
    {
        get => (string?)GetValue(IconSvgUriProperty);
        set => SetValue(IconSvgUriProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional maximum width for the pill text before ellipsis trimming.
    /// </summary>
    public double MaxTextWidth
    {
        get => (double)GetValue(MaxTextWidthProperty);
        set => SetValue(MaxTextWidthProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusPill pill)
        {
            pill.ApplyContent();
        }
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusPill pill)
        {
            pill.ApplyTone();
        }
    }

    private static void OnTypographyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusPill pill)
        {
            pill.ApplyTypography();
        }
    }

    private static void OnIconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusPill pill)
        {
            pill.ApplyIcon();
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        SvgImageSourceCache.AttachScaleListener(this, ref _subscribedXamlRoot, OnXamlRootChanged);
        ApplyContent();
        ApplyTypography();
        ApplyTone();
        ApplyIcon();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
        => SvgImageSourceCache.DetachScaleListener(ref _subscribedXamlRoot, OnXamlRootChanged);

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(IconSvgUri))
        {
            ApplyIcon();
        }
    }

    private void ApplyContent()
    {
        PillText.Text = Text ?? string.Empty;
        PillText.MaxWidth = MaxTextWidth;
    }

    private void ApplyTone()
        => _ = VisualStateManager.GoToState(this, Tone.ToString(), false);

    private void ApplyTypography()
    {
        var styleKey = IsMonospace ? "MonospaceCaptionTextBlockStyle" : "CaptionTextBlockStyle";
        if (Application.Current.Resources.TryGetValue(styleKey, out var resource) && resource is Style style)
        {
            PillText.Style = style;
        }
    }

    private void ApplyIcon()
    {
        if (!string.IsNullOrWhiteSpace(IconSvgUri))
        {
            var rasterPx = SvgImageSourceCache.ComputeRasterPixelSize(14.0, XamlRoot?.RasterizationScale ?? 1.0);
            if (!string.Equals(_appliedSvgUri, IconSvgUri, StringComparison.Ordinal) || _appliedRasterPx != rasterPx)
            {
                var source = SvgImageSourceCache.GetOrCreate(IconSvgUri, rasterPx);
                PillSvgIcon.Source = source;
                _appliedSvgUri = source is not null ? IconSvgUri : null;
                _appliedRasterPx = source is not null ? rasterPx : 0;
            }

            PillSvgIcon.Visibility = PillSvgIcon.Source is not null ? Visibility.Visible : Visibility.Collapsed;
            PillGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        _appliedSvgUri = null;
        _appliedRasterPx = 0;
        PillSvgIcon.Source = null;
        PillSvgIcon.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(Glyph))
        {
            PillGlyph.Glyph = Glyph;
            PillGlyph.Visibility = Visibility.Visible;
        }
        else
        {
            PillGlyph.Visibility = Visibility.Collapsed;
        }
    }
}
