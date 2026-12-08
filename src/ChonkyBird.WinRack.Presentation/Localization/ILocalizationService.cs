using ChonkyBird.WinRack.Core.Foundation.Localization;

namespace ChonkyBird.WinRack.Presentation.Localization;

/// <summary>
/// Provides UI-agnostic localized resource lookups backed by the host UI language configuration.
/// </summary>
public interface ILocalizationService
{
    /// <summary>
    /// Gets the active language setting.
    /// </summary>
    WinRackLanguage CurrentLanguage { get; }

    /// <summary>
    /// Resolves a localized string by resource key.
    /// </summary>
    /// <param name="resourceKey">Resource identifier.</param>
    /// <returns>The localized string, or a fallback key when absent.</returns>
    string GetString(string resourceKey);

    /// <summary>
    /// Resolves and formats a localized string template with the specified format arguments.
    /// </summary>
    /// <param name="resourceKey">Resource identifier.</param>
    /// <param name="args">Template format arguments.</param>
    /// <returns>The formatted localized text.</returns>
    string Format(string resourceKey, params object[] args);
}
