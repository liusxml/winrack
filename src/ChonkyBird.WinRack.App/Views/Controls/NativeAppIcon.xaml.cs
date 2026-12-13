using System.Runtime.InteropServices.WindowsRuntime;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Displays an application or shortcut icon inside a Fluent chip by checking bundled developer-tool SVGs first,
/// then asynchronously extracting the native Windows Shell icon via <see cref="NativeShellIconService"/>,
/// and falling back cleanly to a Segoe Fluent Icons glyph.
/// </summary>
public sealed partial class NativeAppIcon : UserControl
{
    /// <summary>
    /// Identifies the <see cref="IconSourcePath"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IconSourcePathProperty = DependencyProperty.Register(
        nameof(IconSourcePath),
        typeof(string),
        typeof(NativeAppIcon),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="KnownAppKey"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty KnownAppKeyProperty = DependencyProperty.Register(
        nameof(KnownAppKey),
        typeof(string),
        typeof(NativeAppIcon),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="FallbackGlyph"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty FallbackGlyphProperty = DependencyProperty.Register(
        nameof(FallbackGlyph),
        typeof(string),
        typeof(NativeAppIcon),
        new PropertyMetadata("\uE756", OnFallbackGlyphChanged));

    /// <summary>
    /// Identifies the <see cref="ChipSize"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ChipSizeProperty = DependencyProperty.Register(
        nameof(ChipSize),
        typeof(double),
        typeof(NativeAppIcon),
        new PropertyMetadata(36.0, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IconSize"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize),
        typeof(double),
        typeof(NativeAppIcon),
        new PropertyMetadata(22.0, OnLayoutPropertyChanged));

    private CancellationTokenSource? _loadCts;
    private XamlRoot? _subscribedXamlRoot;
    private long _loadGeneration;
    private bool _needsRefreshOnLoad;
    private bool _refreshQueued;
    private string? _appliedSvgUri;
    private int _appliedRasterPx;

    /// <summary>
    /// Initializes a new instance of the <see cref="NativeAppIcon"/> class.
    /// </summary>
    public NativeAppIcon()
    {
        InitializeComponent();
        ApplyLayout();
        FallbackIcon.Glyph = FallbackGlyph;
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    /// <summary>
    /// Gets or sets the local executable, shortcut (<c>.lnk</c>), or directory path to extract a Shell icon from.
    /// </summary>
    public string? IconSourcePath
    {
        get => (string?)GetValue(IconSourcePathProperty);
        set => SetValue(IconSourcePathProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional Scoop package or tool identifier checked against <see cref="IconAssetCatalog"/>
    /// before probing the local Shell icon.
    /// </summary>
    public string? KnownAppKey
    {
        get => (string?)GetValue(KnownAppKeyProperty);
        set => SetValue(KnownAppKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets the fallback Segoe Fluent Icons glyph shown while loading or when extraction yields no bitmap.
    /// </summary>
    public string FallbackGlyph
    {
        get => (string)GetValue(FallbackGlyphProperty);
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
    /// Gets or sets the inner icon width and height in DIPs.
    /// </summary>
    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NativeAppIcon control)
        {
            control.QueueVisualRefresh();
        }
    }

    private static void OnFallbackGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NativeAppIcon control)
        {
            control.FallbackIcon.Glyph = string.IsNullOrWhiteSpace(control.FallbackGlyph)
                ? "\uE756"
                : control.FallbackGlyph;
        }
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NativeAppIcon control)
        {
            control.ApplyLayout();
            control.QueueVisualRefresh();
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        SvgImageSourceCache.AttachScaleListener(this, ref _subscribedXamlRoot, OnXamlRootChanged);
        if (_needsRefreshOnLoad || _appliedSvgUri is not null)
        {
            _needsRefreshOnLoad = false;
            ScheduleVisualRefresh();
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        SvgImageSourceCache.DetachScaleListener(ref _subscribedXamlRoot, OnXamlRootChanged);
        _loadGeneration++;
        CancelPendingLoad();
        _refreshQueued = false;
        _needsRefreshOnLoad = true;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_appliedSvgUri is not null)
        {
            QueueVisualRefresh();
        }
    }

    private void QueueVisualRefresh()
    {
        if (!IsLoaded)
        {
            _needsRefreshOnLoad = true;
            return;
        }

        if (_refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        if (DispatcherQueue is { } dispatcher)
        {
            _ = dispatcher.TryEnqueue(() =>
            {
                _refreshQueued = false;
                if (IsLoaded)
                {
                    ScheduleVisualRefresh();
                }
            });
        }
        else
        {
            _refreshQueued = false;
            ScheduleVisualRefresh();
        }
    }

    private void ApplyLayout()
    {
        var outerSize = Math.Max(20.0, ChipSize);
        var innerSize = Math.Max(14.0, IconSize);

        ChipBorder.Width = outerSize;
        ChipBorder.Height = outerSize;
        ChipBorder.CornerRadius = new CornerRadius(outerSize >= 36.0 ? 8.0 : 4.0);
        IconImage.Width = innerSize;
        IconImage.Height = innerSize;
        FallbackIcon.FontSize = Math.Max(13.0, innerSize * 0.72);
    }

    private void ScheduleVisualRefresh()
    {
        var generation = ++_loadGeneration;
        CancelPendingLoad();

        // 1. Prefer bespoke bundled SVG when the package/tool has an official vector emblem.
        var knownSvgUri = IconAssetCatalog.TryResolveKnownAppSvgUri(KnownAppKey);
        if (!string.IsNullOrWhiteSpace(knownSvgUri))
        {
            var rasterPx = SvgImageSourceCache.ComputeRasterPixelSize(IconSize, XamlRoot?.RasterizationScale ?? 1.0);
            if (!string.Equals(_appliedSvgUri, knownSvgUri, StringComparison.Ordinal) || _appliedRasterPx != rasterPx)
            {
                var svgSource = SvgImageSourceCache.GetOrCreate(knownSvgUri, rasterPx);
                if (svgSource is not null)
                {
                    _appliedSvgUri = knownSvgUri;
                    _appliedRasterPx = rasterPx;
                    IconImage.Source = svgSource;
                }
            }

            if (IconImage.Source is not null)
            {
                IconImage.Visibility = Visibility.Visible;
                FallbackIcon.Visibility = Visibility.Collapsed;
                return;
            }
        }

        // 2. Show fallback glyph immediately to avoid stale icons during ListView recycling.
        _appliedSvgUri = null;
        _appliedRasterPx = 0;
        IconImage.Source = null;
        IconImage.Visibility = Visibility.Collapsed;
        FallbackIcon.Glyph = string.IsNullOrWhiteSpace(FallbackGlyph) ? "\uE756" : FallbackGlyph;
        FallbackIcon.Visibility = Visibility.Visible;

        var targetPath = IconSourcePath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        if (!IsLoaded)
        {
            _needsRefreshOnLoad = true;
            return;
        }

        var iconService = (Application.Current as App)?.Services.GetService<NativeShellIconService>();
        if (iconService is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadNativeIconAsync(iconService, targetPath, generation, cts.Token);
    }

    private async Task LoadNativeIconAsync(
        NativeShellIconService iconService,
        string targetPath,
        long generation,
        CancellationToken cancellationToken)
    {
        ExtractedIcon? extracted;
        try
        {
            extracted = await iconService.GetIconAsync(targetPath, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested ||
            !IsLoaded ||
            generation != _loadGeneration ||
            extracted is null ||
            extracted.Width <= 0 ||
            extracted.Height <= 0)
        {
            return;
        }

        var bitmap = CreateWriteableBitmap(extracted);
        if (bitmap is null || !IsLoaded || generation != _loadGeneration)
        {
            return;
        }

        IconImage.Source = bitmap;
        IconImage.Visibility = Visibility.Visible;
        FallbackIcon.Visibility = Visibility.Collapsed;
    }

    private static WriteableBitmap? CreateWriteableBitmap(ExtractedIcon extracted)
    {
        var expectedBytes = (long)extracted.Width * extracted.Height * 4L;
        if (expectedBytes <= 0 ||
            expectedBytes > int.MaxValue ||
            extracted.Bgra32Pixels.Length < expectedBytes)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(extracted.Width, extracted.Height);
        using var pixelStream = bitmap.PixelBuffer.AsStream();
        pixelStream.Write(extracted.Bgra32Pixels, 0, (int)expectedBytes);
        bitmap.Invalidate();
        return bitmap;
    }

    private void CancelPendingLoad()
    {
        var previous = _loadCts;
        _loadCts = null;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Cancellation source already disposed during rapid item recycling.
            }

            previous.Dispose();
        }
    }
}
