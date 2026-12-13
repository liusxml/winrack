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
        var formatted = CoreErrorMessageProvider.FormatFailure(redacted, culture);
        var guidance = GetFailureRecoveryGuidance(failure.Code);
        return string.IsNullOrWhiteSpace(guidance)
            ? formatted
            : $"{formatted} {guidance}";
    }

    private string? GetFailureRecoveryGuidance(WinRackErrorCode code) => code switch
    {
        WinRackErrorCode.LockBusy => Localization.GetStringOrFallback(
            "ErrorRecovery_LockBusy",
            "Wait for the other WinRack window or CLI command to finish, then try again."),
        WinRackErrorCode.DeveloperModeDisabled => Localization.GetStringOrFallback(
            "ErrorRecovery_DeveloperModeDisabled",
            "Enable Developer Mode in Windows Settings > System > For developers, or run the fix from Maintenance & checkup."),
        WinRackErrorCode.NetworkError => Localization.GetStringOrFallback(
            "ErrorRecovery_NetworkError",
            "Check your internet connection or verify the unified proxy settings on the Settings page, then retry."),
        _ => null,
    };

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

    /// <summary>
    /// Resolves a localized human-readable summary for a canonical Checkup rule evaluation result,
    /// translating standard pass/warning/error summaries while preserving dynamic details.
    /// </summary>
    /// <param name="ruleId">Canonical Checkup rule identifier.</param>
    /// <param name="severity">Evaluated severity for the rule.</param>
    /// <param name="fallbackSummary">Default diagnostic summary returned by <c>Core</c>.</param>
    /// <returns>Localized summary string or <paramref name="fallbackSummary"/> when unmapped.</returns>
    public string GetCheckupRuleSummary(string ruleId, CheckupSeverity severity, string fallbackSummary)
    {
        if (string.IsNullOrWhiteSpace(ruleId) || string.IsNullOrWhiteSpace(fallbackSummary))
        {
            return fallbackSummary;
        }

        if (severity == CheckupSeverity.Pass)
        {
            return LocalizePassSummary(ruleId, fallbackSummary);
        }

        return LocalizeNonPassSummary(ruleId, severity, fallbackSummary);
    }

    private string LocalizePassSummary(string ruleId, string fallbackSummary) => ruleId.ToLowerInvariant() switch
    {
        "baseline.aria2" => Localization.GetStringOrFallback("CheckupSummary_Aria2_Pass", fallbackSummary),
        "baseline.extract-tools" => Localization.GetStringOrFallback("CheckupSummary_ExtractTools_Pass", fallbackSummary),
        "baseline.scoop-polish" => Localization.GetStringOrFallback("CheckupSummary_ScoopPolish_Pass", fallbackSummary),
        "baseline.extras-bucket" => Localization.GetStringOrFallback("CheckupSummary_ExtrasBucket_Pass", fallbackSummary),
        "baseline.long-paths" => Localization.GetStringOrFallback("CheckupSummary_LongPaths_Pass", fallbackSummary),
        "baseline.developer-mode" => Localization.GetStringOrFallback("CheckupSummary_DeveloperMode_Pass", fallbackSummary),
        "health.core-tools" => Localization.GetStringOrFallback("CheckupSummary_CoreTools_Pass", fallbackSummary),
        "health.windows-terminal" => Localization.GetStringOrFallback("CheckupSummary_WindowsTerminal_Pass", fallbackSummary),
        _ => fallbackSummary,
    };

    private string LocalizeNonPassSummary(string ruleId, CheckupSeverity severity, string fallbackSummary)
    {
        if (severity == CheckupSeverity.PolicyLocked)
        {
            return Localization.GetStringOrFallback("CheckupSummary_DeveloperMode_PolicyLocked", fallbackSummary);
        }

        if (fallbackSummary.StartsWith("Missing core tools: ", StringComparison.Ordinal))
        {
            var tools = fallbackSummary["Missing core tools: ".Length..].TrimEnd('.');
            return Localization.FormatOrFallback("CheckupSummary_MissingTools_Format", fallbackSummary, tools);
        }

        if (fallbackSummary.StartsWith("Scoop usability polish keys need attention: ", StringComparison.Ordinal))
        {
            var keys = fallbackSummary["Scoop usability polish keys need attention: ".Length..].TrimEnd('.');
            return Localization.FormatOrFallback("CheckupSummary_ScoopPolish_AttentionFormat", fallbackSummary, keys);
        }

        if (string.Equals(ruleId, "baseline.extract-tools", StringComparison.OrdinalIgnoreCase))
        {
            return LocalizeExtractToolsNonPassSummary(fallbackSummary);
        }

        return ruleId.ToLowerInvariant() switch
        {
            "baseline.aria2" when fallbackSummary.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_ScoopUnavailable", fallbackSummary),
            "baseline.aria2" when fallbackSummary.Contains("parameters differ", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_Aria2_ParamsAttention", fallbackSummary),
            "baseline.aria2" when !fallbackSummary.Contains("could not be parsed", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_Aria2_Attention", fallbackSummary),
            "baseline.extras-bucket" when fallbackSummary.Contains("not added yet", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_ExtrasBucket_Missing", fallbackSummary),
            "baseline.long-paths" when fallbackSummary.Contains("disabled", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_LongPaths_Disabled", fallbackSummary),
            "baseline.developer-mode" when fallbackSummary.Contains("disabled", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_DeveloperMode_Disabled", fallbackSummary),
            "health.windows-terminal" when fallbackSummary.Contains("not found", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_WindowsTerminal_Missing", fallbackSummary),
            "health.windows-terminal" when fallbackSummary.Contains("another host", StringComparison.OrdinalIgnoreCase)
                => Localization.GetStringOrFallback("CheckupSummary_WindowsTerminal_NotDefault", fallbackSummary),
            _ => fallbackSummary,
        };
    }

    private string LocalizeExtractToolsNonPassSummary(string fallbackSummary)
    {
        if (fallbackSummary.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return Localization.GetStringOrFallback("CheckupSummary_ScoopUnavailable", fallbackSummary);
        }

        if (fallbackSummary.Contains("could not be parsed", StringComparison.OrdinalIgnoreCase))
        {
            return fallbackSummary;
        }

        var parts = new List<string>(3);
        if (fallbackSummary.StartsWith("Missing tools: ", StringComparison.Ordinal))
        {
            var detail = ExtractBeforeFirstPeriod(fallbackSummary["Missing tools: ".Length..]);
            parts.Add(Localization.FormatOrFallback(
                "CheckupSummary_ExtractTools_AttentionFormat",
                $"Uninstalled extractors: {detail}.",
                detail));
        }

        if (fallbackSummary.Contains("use_lessmsi is not enabled", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(Localization.GetStringOrFallback(
                "CheckupSummary_ExtractTools_UseLessMsiDisabled",
                "use_lessmsi is not enabled."));
        }

        if (fallbackSummary.Contains("use_external_7zip=true", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(Localization.GetStringOrFallback(
                "CheckupSummary_ExtractTools_External7ZipOverride",
                "use_external_7zip=true overrides Scoop-managed 7zip."));
        }

        return parts.Count > 0
            ? string.Join(" ", parts)
            : Localization.GetStringOrFallback("CheckupSummary_ExtractTools_ConfigAttention", fallbackSummary);
    }

    private static string ExtractBeforeFirstPeriod(string text)
    {
        var idx = text.IndexOf('.');
        return idx > 0 ? text[..idx].Trim() : text.Trim();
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
