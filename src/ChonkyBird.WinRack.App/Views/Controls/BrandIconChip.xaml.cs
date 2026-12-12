using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Renders a packaged SVG brand/tool/SDK emblem inside a theme-adaptive rounded Fluent icon chip,
/// falling back gracefully to a Segoe Fluent Icons glyph when no SVG URI is supplied.
/// </summary>
public sealed partial class BrandIconChip : UserControl
{
    /// <summary>
    /// Identifies the <see cref="SvgUri"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SvgUriProperty = DependencyProperty.Register(
        nameof(SvgUri),
        typeof(string),
        typeof(BrandIconChip),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="FallbackGlyph"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty FallbackGlyphProperty = DependencyProperty.Register(
        nameof(FallbackGlyph),
        typeof(string),
        typeof(BrandIconChip),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="ChipSize"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ChipSizeProperty = DependencyProperty.Register(
        nameof(ChipSize),
        typeof(double),
        typeof(BrandIconChip),
        new PropertyMetadata(28.0, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IconSize"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize),
        typeof(double),
        typeof(BrandIconChip),
        new PropertyMetadata(18.0, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="ChipCornerRadius"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ChipCornerRadiusProperty = DependencyProperty.Register(
        nameof(ChipCornerRadius),
        typeof(double),
        typeof(BrandIconChip),
        new PropertyMetadata(6.0, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="ShowChipChrome"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ShowChipChromeProperty = DependencyProperty.Register(
        nameof(ShowChipChrome),
        typeof(bool),
        typeof(BrandIconChip),
        new PropertyMetadata(true, OnLayoutPropertyChanged));

    private string? _appliedSvgUri;
    private double _appliedRasterSize;

    /// <summary>
    /// Initializes a new instance of the <see cref="BrandIconChip"/> class.
    /// </summary>
    public BrandIconChip()
    {
        InitializeComponent();
        ApplyLayout();
        ApplyVisual();
    }

    /// <summary>
    /// Gets or sets the packaged <c>ms-appx:///</c> URI pointing to the SVG icon asset.
    /// </summary>
    public string? SvgUri
    {
        get => (string?)GetValue(SvgUriProperty);
        set => SetValue(SvgUriProperty, value);
    }

    /// <summary>
    /// Gets or sets the fallback Segoe Fluent Icons glyph displayed when <see cref="SvgUri"/> is empty.
    /// </summary>
    public string? FallbackGlyph
    {
        get => (string?)GetValue(FallbackGlyphProperty);
        set => SetValue(FallbackGlyphProperty, value);
    }

    /// <summary>
    /// Gets or sets the outer chip width and height in DIPs.
    /// </summary>
    public double ChipSize
    {
        get => (double)GetValue(ChipSizeProperty);
        set => SetValue(ChipSizeProperty, value);
    }

    /// <summary>
    /// Gets or sets the inner SVG artwork width and height in DIPs.
    /// </summary>
    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    /// <summary>
    /// Gets or sets the corner radius applied to the chip container.
    /// </summary>
    public double ChipCornerRadius
    {
        get => (double)GetValue(ChipCornerRadiusProperty);
        set => SetValue(ChipCornerRadiusProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the subtle rounded chip background and border are shown.
    /// </summary>
    public bool ShowChipChrome
    {
        get => (bool)GetValue(ShowChipChromeProperty);
        set => SetValue(ShowChipChromeProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BrandIconChip chip)
        {
            chip.ApplyLayout();
            chip.ApplyVisual();
        }
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BrandIconChip chip)
        {
            chip.ApplyLayout();
        }
    }

    private void ApplyLayout()
    {
        var outerSize = Math.Max(14.0, ChipSize);
        var innerSize = Math.Max(12.0, IconSize);

        RootGrid.Width = ShowChipChrome ? outerSize : innerSize;
        RootGrid.Height = ShowChipChrome ? outerSize : innerSize;
        ChipChromeBorder.CornerRadius = new CornerRadius(Math.Max(0.0, ChipCornerRadius));
        ChipChromeBorder.Visibility = ShowChipChrome ? Visibility.Visible : Visibility.Collapsed;

        SvgImage.Width = innerSize;
        SvgImage.Height = innerSize;
        FallbackIcon.FontSize = Math.Max(12.0, innerSize * 0.78);
    }

    private void ApplyVisual()
    {
        var uriText = SvgUri;
        if (!string.IsNullOrWhiteSpace(uriText) && Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
        {
            var rasterSize = Math.Ceiling(Math.Max(16.0, IconSize) * 2.0);
            if (!string.Equals(_appliedSvgUri, uriText, StringComparison.Ordinal) ||
                Math.Abs(_appliedRasterSize - rasterSize) > 0.5)
            {
                _appliedSvgUri = uriText;
                _appliedRasterSize = rasterSize;
                SvgImage.Source = new SvgImageSource(uri)
                {
                    RasterizePixelWidth = rasterSize,
                    RasterizePixelHeight = rasterSize,
                };
            }

            SvgImage.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
            return;
        }

        _appliedSvgUri = null;
        _appliedRasterSize = 0;
        SvgImage.Source = null;
        SvgImage.Visibility = Visibility.Collapsed;

        var glyph = FallbackGlyph;
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            FallbackIcon.Glyph = glyph;
            FallbackIcon.Visibility = Visibility.Visible;
        }
        else
        {
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
    }
}
