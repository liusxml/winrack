using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Presentation.Localization;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Settings;

internal sealed record ProxyPreviewProjection(
    string ScoopPreviewDisplay,
    string VfoxPreviewDisplay,
    bool HasScoopSocksWarning);

internal static class UnifiedProxyStatusHelper
{
    public static string FormatSimpleProxySummary(
        bool enabled,
        bool aligned,
        ILocalizationService loc,
        string alignedFallback = "Unified proxy active & aligned")
    {
        if (!enabled)
        {
            return loc.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        }

        if (!aligned)
        {
            return loc.GetStringOrFallback("Overview_Proxy_OutOfSync", "Scoop & vfox proxy out of sync");
        }

        return loc.GetStringOrFallback("Overview_Proxy_Aligned", alignedFallback);
    }

    public static string FormatSettingsAlignmentSummary(
        UnifiedProxySnapshot snapshot,
        ILocalizationService loc)
    {
        var anyEnabled = snapshot.ScoopProxyEnabled || snapshot.VfoxProxyEnabled;
        if (!anyEnabled && snapshot.WinRackMode == WinRackProxyMode.None)
        {
            return loc.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        }

        if (!snapshot.IsAligned || !snapshot.ScoopSyncedWithWinRack || !snapshot.VfoxSyncedWithWinRack)
        {
            return loc.GetStringOrFallback("Overview_Proxy_OutOfSync", "Scoop & vfox proxy out of sync");
        }

        if (snapshot.WinRackMode == WinRackProxyMode.System)
        {
            return loc.GetStringOrFallback("Settings_Proxy_ModeSystemSummary", "Follow system proxy (synced)");
        }

        return loc.GetStringOrFallback("Overview_Proxy_Aligned", "Unified proxy active & aligned");
    }

    public static string ResolveEngineProxyDisplay(
        bool detected,
        bool enabled,
        string? redactedDisplay,
        string offLabel,
        string notDetectedLabel)
    {
        if (!detected)
        {
            return notDetectedLabel;
        }

        if (enabled)
        {
            return string.IsNullOrWhiteSpace(redactedDisplay) ? "On" : redactedDisplay;
        }

        return string.IsNullOrWhiteSpace(redactedDisplay) ? offLabel : $"{offLabel} ({redactedDisplay})";
    }

    public static ProxyPreviewProjection BuildProxyPreviews(
        WinRackProxyMode selectedMode,
        string? draftInput,
        string? persistedCustomDisplay,
        bool snapshotHasSocksWarning)
    {
        if (selectedMode == WinRackProxyMode.System)
        {
            return new ProxyPreviewProjection("default", "enable: false (system env)", false);
        }

        if (selectedMode == WinRackProxyMode.None)
        {
            return new ProxyPreviewProjection("none", "enable: false", false);
        }

        var draft = draftInput?.Trim();
        var effectivePreview = !string.IsNullOrWhiteSpace(draft)
            ? draft
            : persistedCustomDisplay;

        if (string.IsNullOrWhiteSpace(effectivePreview))
        {
            return new ProxyPreviewProjection("(enter proxy URL)", "(enter proxy URL)", snapshotHasSocksWarning);
        }

        var candidate = effectivePreview.Contains("://", StringComparison.Ordinal)
            ? effectivePreview
            : $"{Uri.UriSchemeHttp}://{effectivePreview}";
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
            var auth = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "***@";
            var port = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : string.Empty;
            var isSocks = uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase);

            var scoopPreview = isSocks
                ? $"{uri.Scheme}://{auth}{host}{port}"
                : $"{auth}{host}{port}";
            var vfoxPreview = $"enable: true · {uri.Scheme}://{auth}{host}{port}";
            return new ProxyPreviewProjection(scoopPreview, vfoxPreview, isSocks);
        }

        var fallbackSocksWarning = snapshotHasSocksWarning ||
                                   effectivePreview.StartsWith("socks", StringComparison.OrdinalIgnoreCase);
        return new ProxyPreviewProjection(effectivePreview, $"enable: true · {effectivePreview}", fallbackSocksWarning);
    }

    public static string FormatSafeProxyDisplay(string? rawProxyUrl, ILocalizationService loc)
    {
        if (string.IsNullOrWhiteSpace(rawProxyUrl))
        {
            return loc.GetStringOrFallback("Sdks_Settings_ProxyNone", "Not configured");
        }

        var trimmed = rawProxyUrl.Trim();
        var hasExplicitScheme = trimmed.Contains("://", StringComparison.Ordinal);
        var candidate = hasExplicitScheme ? trimmed : $"{Uri.UriSchemeHttp}://{trimmed}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return loc.GetStringOrFallback("Sdks_Settings_ProxyConfiguredHidden", "Configured (credentials hidden)");
        }

        var host = uri.HostNameType == UriHostNameType.IPv6
            ? $"[{uri.IdnHost}]"
            : uri.IdnHost;
        var authorityPrefix = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "***@";
        var portSuffix = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : string.Empty;
        return hasExplicitScheme
            ? $"{uri.Scheme}://{authorityPrefix}{host}{portSuffix}"
            : $"{authorityPrefix}{host}{portSuffix}";
    }

    public static string FormatPartialApplyErrors(
        UnifiedProxyApplyResult outcome,
        ErrorCodeLocalizer localizer)
    {
        List<string> errors = [];
        if (outcome.SettingsFailure is { } settingsFail)
        {
            errors.Add($"WinRack: {localizer.FormatFailure(settingsFail)}");
        }

        if (outcome.ScoopFailure is { } scoopFail)
        {
            errors.Add($"Scoop: {localizer.FormatFailure(scoopFail)}");
        }

        if (outcome.VfoxFailure is { } vfoxFail)
        {
            errors.Add($"vfox: {localizer.FormatFailure(vfoxFail)}");
        }

        return string.Join(" | ", errors);
    }
}
