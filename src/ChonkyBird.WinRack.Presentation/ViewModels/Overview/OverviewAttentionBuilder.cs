using System.Globalization;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Overview;

internal static class OverviewAttentionBuilder
{
    public static bool IsActionableCheckupIssue(CheckupItemResult item)
        => !item.IsDismissed && item.Severity is CheckupSeverity.Warning or CheckupSeverity.Error;

    public static List<OverviewAttentionItem> BuildAttentionItems(
        IReadOnlyList<PathShadowConflict> activeConflicts,
        CheckupReport? checkupReport,
        int brokenShortcuts,
        bool proxyAligned,
        ScoopStorageMetrics? storageMetrics,
        TerminalInfraSnapshot? terminalSnapshot,
        ErrorCodeLocalizer localizer)
    {
        var loc = localizer.Localization;
        var items = new List<OverviewAttentionItem>();

        foreach (var conflict in activeConflicts)
        {
            var title = loc.FormatOrFallback(
                "Overview_Todo_PathConflict_Title",
                $"Command '{conflict.CommandName}' shadowed on PATH",
                conflict.CommandName);
            var winningPath = conflict.WinningEntry.FilePath;
            var subtitle = loc.FormatOrFallback(
                "Overview_Todo_PathConflict_Subtitle",
                $"{winningPath} takes precedence over managed version.",
                winningPath);
            items.Add(new OverviewAttentionItem(
                title,
                subtitle,
                OverviewAttentionSeverity.Warning,
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Diagnostics),
                loc.GetStringOrFallback("Overview_Alert_Action_Inspect", "Inspect")));
        }

        if (checkupReport is not null)
        {
            foreach (var rule in checkupReport.Items)
            {
                if (!IsActionableCheckupIssue(rule))
                {
                    continue;
                }

                var severity = rule.Severity == CheckupSeverity.Error
                    ? OverviewAttentionSeverity.Error
                    : OverviewAttentionSeverity.Warning;
                items.Add(new OverviewAttentionItem(
                    localizer.GetCheckupRuleTitle(rule.RuleId, rule.Title),
                    localizer.GetCheckupRuleSummary(rule.RuleId, rule.Severity, rule.Summary),
                    severity,
                    AppPageKey.Apps,
                    new AppsNavigationRequest(AppsSubTab.Maintenance),
                    loc.GetStringOrFallback("Overview_Todo_Action_Fix", "Go fix"),
                    rule.RequiresElevation));
            }
        }

        if (brokenShortcuts > 0)
        {
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_BrokenShortcuts_Title", $"{brokenShortcuts} broken Quick Launch shortcut(s)", brokenShortcuts),
                loc.GetStringOrFallback("Overview_Alert_BrokenShortcuts_Subtitle", "One or more managed shortcuts point to missing targets or need cleanup."),
                OverviewAttentionSeverity.Error,
                AppPageKey.Run,
                new RunNavigationRequest(FilterBrokenOnly: true),
                loc.GetStringOrFallback("Overview_Alert_Action_Repair", "Clean up")));
        }

        if (!proxyAligned)
        {
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_ProxyMismatch_Title", "Proxy configuration mismatch"),
                loc.GetStringOrFallback("Overview_Alert_ProxyMismatch_Subtitle", "Scoop and vfox currently use different proxy settings. Align them in Settings."),
                OverviewAttentionSeverity.Warning,
                AppPageKey.Settings,
                new SettingsNavigationRequest("proxy"),
                loc.GetStringOrFallback("Overview_Alert_Action_Configure", "Configure")));
        }

        if (terminalSnapshot is not null && (!terminalSnapshot.WindowsTerminalInstalled || !terminalSnapshot.PowerShell7Installed))
        {
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Title", "Recommended terminal tools available"),
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Subtitle", "Install Windows Terminal or PowerShell 7 via official Microsoft Store / WinGet in Terminal Tools."),
                OverviewAttentionSeverity.Info,
                AppPageKey.Terminal,
                new TerminalNavigationRequest("infra"),
                loc.GetStringOrFallback("Overview_Alert_Action_Configure", "Configure")));
        }

        if (storageMetrics is not null && (storageMetrics.CacheBytes >= 100L * 1024 * 1024 || storageMetrics.OldVersionDirectoryCount >= 5))
        {
            var sizeText = FormatByteSize(storageMetrics.CacheBytes);
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_Storage_Title", "Reclaimable Scoop disk space"),
                loc.FormatOrFallback("Overview_Alert_Storage_Subtitle", $"{sizeText} cached downloads and {storageMetrics.OldVersionDirectoryCount} old version directories can be cleaned.", sizeText, storageMetrics.OldVersionDirectoryCount),
                OverviewAttentionSeverity.Info,
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Maintenance),
                loc.GetStringOrFallback("Overview_Alert_Action_Clean", "Clean up")));
        }

        return items;
    }

    public static List<OverviewSdkQuickSwitchItem> BuildSdkQuickSwitchItems(
        IReadOnlyList<VfoxInstalledSdk> installedSdks,
        ILocalizationService loc)
    {
        var unsetLabel = loc.GetStringOrFallback("Overview_SdkSwitch_UnsetOption", "-- Unset global (unuse -g) --");
        var inactiveBadge = loc.GetStringOrFallback("Overview_SdkSwitch_InactiveBadge", "Inactive");
        var linkedSuffix = loc.GetStringOrFallback("Overview_SdkSwitch_LinkedSuffix", "(linked)");
        var list = new List<OverviewSdkQuickSwitchItem>(installedSdks.Count);

        foreach (var sdk in installedSdks)
        {
            var unsetOption = new OverviewSdkVersionOption(null, unsetLabel);
            var options = new List<OverviewSdkVersionOption>(sdk.Versions.Count + 1) { unsetOption };
            var selectedOption = unsetOption;

            foreach (var version in sdk.Versions)
            {
                var label = version.IsLinkedExternal ? $"{version.Version} {linkedSuffix}" : version.Version;
                var option = new OverviewSdkVersionOption(version.Version, label);
                options.Add(option);
                if (!string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion) &&
                    string.Equals(version.Version, sdk.ActiveGlobalVersion, StringComparison.OrdinalIgnoreCase))
                {
                    selectedOption = option;
                }
            }

            var activeBadge = string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion)
                ? inactiveBadge
                : $"v{sdk.ActiveGlobalVersion}";
            var accessibleName = loc.FormatOrFallback(
                "Overview_SdkSwitch_ComboAccessibleName",
                $"Select global version for {sdk.SdkName}",
                sdk.SdkName);

            list.Add(new OverviewSdkQuickSwitchItem(
                sdk.SdkName,
                string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion) ? null : sdk.ActiveGlobalVersion,
                activeBadge,
                options,
                selectedOption,
                accessibleName));
        }

        return list;
    }

    public static string FormatGlobalSwitchStatus(
        string sdkName,
        string? targetVersion,
        bool broadcastSucceeded,
        ILocalizationService loc)
    {
        if (targetVersion is null)
        {
            return loc.FormatOrFallback(
                "Overview_Status_SdkUnset",
                $"Unset global {sdkName} version.",
                sdkName);
        }

        return broadcastSucceeded
            ? loc.FormatOrFallback(
                "Overview_Status_SdkSwitchedBroadcast",
                $"Switched global {sdkName} to {targetVersion} (environment update broadcasted).",
                sdkName,
                targetVersion)
            : loc.FormatOrFallback(
                "Overview_Status_SdkSwitched",
                $"Switched global {sdkName} to {targetVersion}.",
                sdkName,
                targetVersion);
    }

    public static string FormatVfoxPathModeBadge(VfoxPathMode? mode) => mode switch
    {
        VfoxPathMode.Baseline => "path.mode: baseline",
        VfoxPathMode.Aggressive => "path.mode: aggressive",
        VfoxPathMode.Legacy => "path.mode: legacy",
        _ => string.Empty,
    };

    public static (string Text, bool Ready) FormatWtPill(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return (loc.GetStringOrFallback("Overview_Strip_WtUnavailable", "WT · Unavailable"), false);
        }

        if (!snapshot.WindowsTerminalInstalled)
        {
            return (loc.GetStringOrFallback("Overview_Strip_WtMissing", "WT · Not installed"), false);
        }

        return snapshot.IsDefaultTerminalConfigured
            ? (loc.GetStringOrFallback("Overview_Strip_WtDefault", "WT · Default terminal"), true)
            : (loc.GetStringOrFallback("Overview_Strip_WtInstalled", "WT · Installed"), true);
    }

    public static (string Text, bool Ready) FormatPwshPill(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return (loc.GetStringOrFallback("Overview_Strip_PwshUnavailable", "PowerShell 7 · Unavailable"), false);
        }

        if (!snapshot.PowerShell7Installed)
        {
            return (loc.GetStringOrFallback("Overview_Strip_PwshMissing", "PowerShell 5.1 only"), false);
        }

        var ver = string.IsNullOrWhiteSpace(snapshot.PowerShell7Version) ? "7+" : $"v{snapshot.PowerShell7Version}";
        var text = snapshot.IsPowerShell7ScoopManaged
            ? $"PowerShell {ver} (Scoop)"
            : $"PowerShell {ver}";
        return (text, true);
    }

    public static string FormatVfoxPill(
        VfoxEnvironmentInfo? vfoxEnv,
        bool vfoxDetected,
        string vfoxVersionDisplay,
        ILocalizationService loc)
        => !vfoxDetected || vfoxEnv is null
            ? loc.GetStringOrFallback("Overview_Strip_VfoxMissing", "vfox · Not detected")
            : $"vfox {vfoxVersionDisplay}";

    public static string? ResolveMatchingScoopVfoxVersion(
        VfoxEnvironmentInfo? vfoxEnv,
        ScoopRootResolution? scoopRoots,
        IReadOnlyList<ScoopInstalledApp> installedApps)
    {
        if (vfoxEnv is not { IsScoopManaged: true } || string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
        {
            return null;
        }

        var vfoxApps = installedApps
            .Where(static a => string.Equals(a.Name, "vfox", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (vfoxApps.Count == 0)
        {
            return null;
        }

        var exePath = vfoxEnv.ExecutablePath;
        if (scoopRoots?.GlobalRoot is { } globalRoot &&
            IsPathUnderRoot(exePath, globalRoot))
        {
            return vfoxApps.FirstOrDefault(static a => a.Scope == ScoopScope.Global)?.Version;
        }

        if (scoopRoots?.UserRoot is { } userRoot &&
            IsPathUnderRoot(exePath, userRoot))
        {
            return vfoxApps.FirstOrDefault(static a => a.Scope == ScoopScope.User)?.Version;
        }

        return vfoxApps.Count == 1 ? vfoxApps[0].Version : null;
    }

    public static string ResolveVfoxStatusLabel(
        VfoxEnvironmentInfo? vfoxEnv,
        bool detected,
        string? scoopInstalledVersion,
        ILocalizationService loc)
    {
        if (!detected || vfoxEnv is null)
        {
            return loc.GetStringOrFallback("Overview_NotDetected", "Not detected");
        }

        if (vfoxEnv.Version is not null)
        {
            return $"v{vfoxEnv.Version}";
        }

        if (!string.IsNullOrWhiteSpace(scoopInstalledVersion))
        {
            var trimmed = scoopInstalledVersion.Trim();
            return trimmed.StartsWith('v') || trimmed.StartsWith('V')
                ? $"v{trimmed[1..]}"
                : $"v{trimmed}";
        }

        return loc.GetStringOrFallback("Overview_Detected", "Installed");
    }

    public static string FormatStorageSummary(ScoopStorageMetrics? metrics, ILocalizationService loc)
    {
        if (metrics is null || (metrics.CacheBytes == 0 && metrics.OldVersionDirectoryCount == 0))
        {
            return loc.GetStringOrFallback("Overview_Storage_Clean", "Cache and old versions clean");
        }

        var sizeText = FormatByteSize(metrics.CacheBytes);
        return loc.FormatOrFallback(
            "Overview_Storage_SummaryFormat",
            $"{sizeText} cache · {metrics.OldVersionDirectoryCount} old versions",
            sizeText,
            metrics.OldVersionDirectoryCount);
    }

    public static string FormatTerminalSummary(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return string.Empty;
        }

        var installedKitCount = snapshot.KitComponents.Count(static c => c.IsInstalled);
        var totalKitCount = snapshot.KitComponents.Count;
        var wtLabel = snapshot.WindowsTerminalInstalled
            ? loc.GetStringOrFallback("Overview_Terminal_WtReady", "Windows Terminal ready")
            : loc.GetStringOrFallback("Overview_Terminal_WtMissing", "Windows Terminal missing");
        string pwshLabel;
        if (!snapshot.PowerShell7Installed)
        {
            pwshLabel = loc.GetStringOrFallback("Overview_Terminal_PwshMissing", "PowerShell 7 missing");
        }
        else if (string.IsNullOrWhiteSpace(snapshot.PowerShell7Version))
        {
            pwshLabel = loc.GetStringOrFallback("Overview_Terminal_PwshReady", "PowerShell 7 ready");
        }
        else
        {
            pwshLabel = loc.FormatOrFallback(
                "Overview_Terminal_PwshVersionFormat",
                $"PowerShell 7 v{snapshot.PowerShell7Version}",
                snapshot.PowerShell7Version);
        }

        return loc.FormatOrFallback(
            "Overview_Terminal_SummaryFormat",
            $"{wtLabel} · {pwshLabel} · {installedKitCount}/{totalKitCount} enhancements",
            wtLabel,
            pwshLabel,
            installedKitCount,
            totalKitCount);
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        var kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
        }

        var mb = kb / 1024.0;
        if (mb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        }

        var gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
    }

    private static bool IsPathUnderRoot(string candidatePath, string rootPath)
    {
        var normalizedRoot = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
