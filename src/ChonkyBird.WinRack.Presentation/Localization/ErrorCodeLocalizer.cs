using System.Collections.Frozen;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Scoop.Checkup;

namespace ChonkyBird.WinRack.Presentation.Localization;

/// <summary>
/// Translates <see cref="WinRackErrorCode"/> values, redacted <see cref="WinRackFailure"/> details,
/// and canonical Checkup rule titles into UI-ready strings aligned with <see cref="ILocalizationService"/>.
/// </summary>
public sealed class ErrorCodeLocalizer
{
    private static readonly FrozenDictionary<string, string> RuleTitleResourceKeys =
        BuildRuleTitleResourceKeys();

    private static readonly FrozenDictionary<string, string> RuleHintResourceKeys =
        BuildRuleHintResourceKeys();

    /// <summary>
    /// Initializes a new <see cref="ErrorCodeLocalizer"/>.
    /// </summary>
    /// <param name="localizationService">Host UI localization provider.</param>
    public ErrorCodeLocalizer(ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(localizationService);
        Localization = localizationService;
    }

    /// <summary>
    /// Gets the underlying UI localization service.
    /// </summary>
    public ILocalizationService Localization { get; }

    /// <summary>
    /// Gets the localized error summary for <paramref name="errorCode"/>.
    /// </summary>
    /// <param name="errorCode">Canonical WinRack error code.</param>
    /// <returns>Localized message text.</returns>
    public string GetErrorMessage(WinRackErrorCode errorCode)
    {
        var culture = ResolveEffectiveCulture();
        return CoreErrorMessageProvider.GetErrorMessage(errorCode, culture);
    }

    /// <summary>
    /// Formats a structured <see cref="WinRackFailure"/> after redacting sensitive diagnostic details.
    /// </summary>
    /// <param name="failure">Structured failure payload.</param>
    /// <returns>Localized failure message with redacted detail.</returns>
    public string FormatFailure(WinRackFailure failure)
    {
        var culture = ResolveEffectiveCulture();
        var sanitizedDetail = string.IsNullOrWhiteSpace(failure.Detail)
            ? failure.Detail
            : SensitiveDataRedactor.Redact(failure.Detail);
        var redacted = new WinRackFailure(failure.Code, sanitizedDetail, failure.Parameters);
        return CoreErrorMessageProvider.FormatFailure(redacted, culture);
    }

    /// <summary>
    /// Resolves a localized title for a canonical Checkup rule ID, falling back to <paramref name="fallbackTitle"/>
    /// when no override resource is registered.
    /// </summary>
    /// <param name="ruleId">Canonical Checkup rule identifier.</param>
    /// <param name="fallbackTitle">Default diagnostic title returned by <c>Core</c>.</param>
    /// <returns>Localized rule title or <paramref name="fallbackTitle"/>.</returns>
    public string GetCheckupRuleTitle(string ruleId, string fallbackTitle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackTitle);

        if (!RuleTitleResourceKeys.TryGetValue(ruleId, out var resourceKey))
        {
            return fallbackTitle;
        }

        return Localization.GetStringOrFallback(resourceKey, fallbackTitle);
    }

    /// <summary>
    /// Resolves a localized remediation hint for a non-passing canonical Checkup rule ID, falling back to
    /// <paramref name="fallbackHint"/> when passing or unmapped.
    /// </summary>
    /// <param name="ruleId">Canonical Checkup rule identifier.</param>
    /// <param name="severity">Evaluated severity for the rule.</param>
    /// <param name="fallbackHint">Default remediation hint returned by <c>Core</c>.</param>
    /// <returns>Localized remediation guidance or <paramref name="fallbackHint"/>.</returns>
    public string? GetCheckupRuleRemediation(string ruleId, CheckupSeverity severity, string? fallbackHint)
    {
        if (severity == CheckupSeverity.Pass || string.IsNullOrWhiteSpace(fallbackHint))
        {
            return fallbackHint;
        }

        if (severity == CheckupSeverity.PolicyLocked)
        {
            return Localization.GetStringOrFallback("CheckupRule_PolicyLocked_Hint", fallbackHint);
        }

        if (severity == CheckupSeverity.Warning &&
            string.Equals(ruleId, "health.core-tools", StringComparison.OrdinalIgnoreCase))
        {
            return Localization.GetStringOrFallback("CheckupRule_CoreTools_HelpersHint", fallbackHint);
        }

        if (string.IsNullOrWhiteSpace(ruleId) || !RuleHintResourceKeys.TryGetValue(ruleId, out var resourceKey))
        {
            return fallbackHint;
        }

        return Localization.GetStringOrFallback(resourceKey, fallbackHint);
    }

    private CultureInfo ResolveEffectiveCulture()
        => Localization.CurrentLanguage.ResolveCulture();

    private static FrozenDictionary<string, string> BuildRuleTitleResourceKeys()
        => FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("baseline.aria2", "CheckupRule_Aria2_Title"),
            KeyValuePair.Create("baseline.extract-tools", "CheckupRule_ExtractTools_Title"),
            KeyValuePair.Create("baseline.scoop-polish", "CheckupRule_ScoopPolish_Title"),
            KeyValuePair.Create("baseline.extras-bucket", "CheckupRule_ExtrasBucket_Title"),
            KeyValuePair.Create("baseline.long-paths", "CheckupRule_LongPaths_Title"),
            KeyValuePair.Create("baseline.developer-mode", "CheckupRule_DeveloperMode_Title"),
            KeyValuePair.Create("health.core-tools", "CheckupRule_CoreTools_Title"),
            KeyValuePair.Create("health.disk-health", "CheckupRule_DiskHealth_Title"),
            KeyValuePair.Create("health.powershell-version", "CheckupRule_PowerShellVersion_Title"),
            KeyValuePair.Create("health.windows-terminal", "CheckupRule_WindowsTerminal_Title"),
        ],
        StringComparer.OrdinalIgnoreCase);

    private static FrozenDictionary<string, string> BuildRuleHintResourceKeys()
        => FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("baseline.aria2", "CheckupRule_Aria2_Hint"),
            KeyValuePair.Create("baseline.extract-tools", "CheckupRule_ExtractTools_Hint"),
            KeyValuePair.Create("baseline.scoop-polish", "CheckupRule_ScoopPolish_Hint"),
            KeyValuePair.Create("baseline.extras-bucket", "CheckupRule_ExtrasBucket_Hint"),
            KeyValuePair.Create("baseline.long-paths", "CheckupRule_LongPaths_Hint"),
            KeyValuePair.Create("baseline.developer-mode", "CheckupRule_DeveloperMode_Hint"),
            KeyValuePair.Create("health.core-tools", "CheckupRule_CoreTools_Hint"),
            KeyValuePair.Create("health.disk-health", "CheckupRule_DiskHealth_Hint"),
            KeyValuePair.Create("health.powershell-version", "CheckupRule_PowerShellVersion_Hint"),
            KeyValuePair.Create("health.windows-terminal", "CheckupRule_WindowsTerminal_Hint"),
        ],
        StringComparer.OrdinalIgnoreCase);
}

internal static class LocalizationServiceExtensions
{
    public static string GetStringOrFallback(
        this ILocalizationService localization,
        string resourceKey,
        string fallback)
    {
        var value = localization.GetString(resourceKey);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, resourceKey, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    public static string FormatOrFallback(
        this ILocalizationService localization,
        string resourceKey,
        string fallback,
        params object[] args)
    {
        var value = localization.Format(resourceKey, args);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, resourceKey, StringComparison.Ordinal)
            ? fallback
            : value;
    }
}
