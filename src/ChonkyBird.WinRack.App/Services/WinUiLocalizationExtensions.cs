using ChonkyBird.WinRack.Presentation.Localization;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Provides fallback resource lookup extensions for WinUI host consumers of <see cref="ILocalizationService"/>.
/// </summary>
internal static class WinUiLocalizationExtensions
{
    /// <summary>
    /// Resolves <paramref name="resourceKey"/> and falls back to <paramref name="fallback"/> when missing.
    /// </summary>
    /// <param name="localization">Target localization service.</param>
    /// <param name="resourceKey">Resource identifier key.</param>
    /// <param name="fallback">Default fallback string when the resource is absent.</param>
    /// <returns>The resolved localized value or <paramref name="fallback"/>.</returns>
    public static string GetStringOrFallback(
        this ILocalizationService localization,
        string resourceKey,
        string fallback)
    {
        ArgumentNullException.ThrowIfNull(localization);
        var resolved = localization.GetString(resourceKey);
        return string.IsNullOrEmpty(resolved) || string.Equals(resolved, resourceKey, StringComparison.Ordinal)
            ? fallback
            : resolved;
    }

    /// <summary>
    /// Formats <paramref name="resourceKey"/> with <paramref name="args"/> and falls back to <paramref name="fallback"/> when missing.
    /// </summary>
    /// <param name="localization">Target localization service.</param>
    /// <param name="resourceKey">Resource identifier key.</param>
    /// <param name="fallback">Default formatted fallback string when the resource is absent.</param>
    /// <param name="args">Format arguments.</param>
    /// <returns>The formatted localized value or <paramref name="fallback"/>.</returns>
    public static string FormatOrFallback(
        this ILocalizationService localization,
        string resourceKey,
        string fallback,
        params object[] args)
    {
        ArgumentNullException.ThrowIfNull(localization);
        var resolved = localization.Format(resourceKey, args);
        return string.IsNullOrEmpty(resolved) || string.Equals(resolved, resourceKey, StringComparison.Ordinal)
            ? fallback
            : resolved;
    }
}
