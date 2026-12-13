using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// UI-thread bounded cache of rasterized <see cref="SvgImageSource"/> instances keyed by URI and pixel size
/// so repeated icon chips avoid redundant vector decoding while staying crisp across DPI scale changes.
/// </summary>
internal static class SvgImageSourceCache
{
    private const int MaxEntries = 128;

    private static readonly Dictionary<(string Uri, int RasterPx), SvgImageSource> Cache = new();
    private static readonly Queue<(string Uri, int RasterPx)> EvictionOrder = new();

    /// <summary>
    /// Attaches <paramref name="handler"/> to <paramref name="element"/>'s current <see cref="XamlRoot.Changed"/> event,
    /// replacing any previous subscription safely.
    /// </summary>
    public static void AttachScaleListener(
        FrameworkElement element,
        ref XamlRoot? subscribedRoot,
        TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> handler)
    {
        if (ReferenceEquals(subscribedRoot, element.XamlRoot))
        {
            return;
        }

        DetachScaleListener(ref subscribedRoot, handler);
        if (element.XamlRoot is { } root)
        {
            root.Changed += handler;
            subscribedRoot = root;
        }
    }

    /// <summary>
    /// Detaches <paramref name="handler"/> from the currently tracked <see cref="XamlRoot"/>, if any.
    /// </summary>
    public static void DetachScaleListener(
        ref XamlRoot? subscribedRoot,
        TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> handler)
    {
        if (subscribedRoot is not null)
        {
            subscribedRoot.Changed -= handler;
            subscribedRoot = null;
        }
    }

    /// <summary>
    /// Computes the integer pixel rasterization size for a logical DIP icon dimension and current scale factor.
    /// </summary>
    /// <param name="iconSizeDip">Logical icon dimension in DIPs.</param>
    /// <param name="rasterizationScale">Current monitor scale factor (<c>XamlRoot.RasterizationScale</c>).</param>
    /// <returns>Clamped pixel size suitable for <see cref="SvgImageSource.RasterizePixelWidth"/>.</returns>
    public static int ComputeRasterPixelSize(double iconSizeDip, double rasterizationScale)
    {
        var clampedDip = Math.Max(14.0, iconSizeDip);
        var clampedScale = Math.Clamp(rasterizationScale, 1.0, 4.0);
        return (int)Math.Ceiling(clampedDip * clampedScale);
    }

    /// <summary>
    /// Returns a cached or newly created <see cref="SvgImageSource"/> rasterized at <paramref name="rasterPx"/>.
    /// Must be invoked on the UI thread.
    /// </summary>
    /// <param name="uriText">Absolute <c>ms-appx:///</c> SVG asset URI.</param>
    /// <param name="rasterPx">Target pixel width and height.</param>
    /// <returns>A shared <see cref="SvgImageSource"/> when <paramref name="uriText"/> is a valid absolute URI; otherwise <see langword="null"/>.</returns>
    public static SvgImageSource? GetOrCreate(string? uriText, int rasterPx)
    {
        if (string.IsNullOrWhiteSpace(uriText) || !Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var normalizedPx = Math.Max(16, rasterPx);
        var key = (uriText, normalizedPx);
        if (Cache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        while (Cache.Count >= MaxEntries && EvictionOrder.Count > 0)
        {
            var oldest = EvictionOrder.Dequeue();
            Cache.Remove(oldest);
        }

        var created = new SvgImageSource(uri)
        {
            RasterizePixelWidth = normalizedPx,
            RasterizePixelHeight = normalizedPx,
        };
        Cache[key] = created;
        EvictionOrder.Enqueue(key);
        return created;
    }
}
