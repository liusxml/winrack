using System.Globalization;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;

namespace ChonkyBird.WinRack.App.Views;

/// <summary>
/// Compile-time safe static text and localized formatting helpers consumed by WinUI 3 <c>{x:Bind}</c> expressions.
/// Configured once from the composition root via <see cref="Configure"/> to avoid runtime Service Locator lookups.
/// </summary>
public static class ViewBindHelpers
{
    private static readonly char[] SdkTreePrefixChars = [' ', '\t', '|', '│', '├', '└', '─', '┬', '•', '*', '>', '-'];
    private static ILocalizationService? _localizationService;

    /// <summary>
    /// Configures the localization service instance used by XAML formatting helpers.
    /// </summary>
    /// <param name="localizationService">Application localization service resolved at composition root startup.</param>
    internal static void Configure(ILocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(localizationService);
        _localizationService = localizationService;
    }

    /// <summary>
    /// Formats a task log entry timestamp and line text into a single-line display string.
    /// </summary>
    /// <param name="timestampUtc">Entry UTC timestamp.</param>
    /// <param name="text">Log message text.</param>
    /// <returns>Formatted local timestamp and log text.</returns>
    public static string FormatLogTimestampAndText(DateTimeOffset timestampUtc, string? text)
        => $"[{timestampUtc.ToLocalTime():HH:mm:ss}] {text ?? string.Empty}";

    /// <summary>
    /// Formats an error task log entry timestamp and line text with an explicit <c>[ERR]</c> text marker
    /// so errors never rely on color alone.
    /// </summary>
    /// <param name="timestampUtc">Entry UTC timestamp.</param>
    /// <param name="text">Error log message text.</param>
    /// <returns>Formatted local timestamp, <c>[ERR]</c> marker, and log text.</returns>
    public static string FormatErrorLogTimestampAndText(DateTimeOffset timestampUtc, string? text)
        => $"[{timestampUtc.ToLocalTime():HH:mm:ss}] [ERR] {text ?? string.Empty}";

    /// <summary>
    /// Returns a localized display label for a Scoop installation scope.
    /// </summary>
    /// <param name="scope">Scoop package scope.</param>
    /// <returns>Localized <c>Global</c> or <c>User</c> label.</returns>
    public static string FormatScopeTag(ScoopScope scope)
        => scope == ScoopScope.Global
            ? _localizationService?.GetStringOrFallback("AppsInstalled_Scope_Global", "Global") ?? "Global"
            : _localizationService?.GetStringOrFallback("AppsInstalled_Scope_User", "User") ?? "User";

    /// <summary>
    /// Formats snapshot creation timestamp, trigger domain, and entry count for display.
    /// </summary>
    /// <param name="createdAtUtc">UTC creation timestamp.</param>
    /// <param name="trigger">Change trigger domain.</param>
    /// <param name="entryCount">Number of captured snapshot entries.</param>
    /// <returns>Concise single-line metadata summary.</returns>
    public static string FormatSnapshotSummary(DateTimeOffset createdAtUtc, ChangeTrigger trigger, int entryCount)
        => $"{createdAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} · {FormatChangeTrigger(trigger)} · {entryCount}";

    private static string FormatChangeTrigger(ChangeTrigger trigger)
        => trigger switch
        {
            ChangeTrigger.CheckupBaseline => _localizationService?.GetStringOrFallback("Settings_Trigger_CheckupBaseline", "Checkup Baseline") ?? "Checkup Baseline",
            ChangeTrigger.Settings => _localizationService?.GetStringOrFallback("Settings_Trigger_Settings", "Settings") ?? "Settings",
            ChangeTrigger.VfoxConfig => _localizationService?.GetStringOrFallback("Settings_Trigger_VfoxConfig", "vfox Config") ?? "vfox Config",
            ChangeTrigger.LauncherRegistry => _localizationService?.GetStringOrFallback("Settings_Trigger_LauncherRegistry", "Launcher Registry") ?? "Launcher Registry",
            ChangeTrigger.PowerShellProfile => _localizationService?.GetStringOrFallback("Settings_Trigger_PowerShellProfile", "PowerShell $PROFILE") ?? "PowerShell $PROFILE",
            ChangeTrigger.TerminalConfig => _localizationService?.GetStringOrFallback("Settings_Trigger_TerminalConfig", "Terminal Config") ?? "Terminal Config",
            ChangeTrigger.UnifiedProxySync => _localizationService?.GetStringOrFallback("Settings_Trigger_UnifiedProxySync", "Unified Proxy Sync") ?? "Unified Proxy Sync",
            _ => trigger.ToString(),
        };

    /// <summary>
    /// Resolves a localized display title for a <see cref="BootstrapStepKind"/> phase.
    /// </summary>
    /// <param name="step">Cold-start bootstrap step kind.</param>
    /// <returns>Localized step heading.</returns>
    public static string BootstrapStepLabel(BootstrapStepKind step)
        => step switch
        {
            BootstrapStepKind.ProxySetup => _localizationService?.GetStringOrFallback("Onboarding_Step_ProxySetup", "Step 1 · Transient Proxy") ?? "Step 1 · Transient Proxy",
            BootstrapStepKind.InstallScoop => _localizationService?.GetStringOrFallback("Onboarding_Step_InstallScoop", "Step 2 · Scoop Environment") ?? "Step 2 · Scoop Environment",
            BootstrapStepKind.PrerequisitesAndVfox => _localizationService?.GetStringOrFallback("Onboarding_Step_PrerequisitesAndVfox", "Step 3 · Windows Prerequisites & vfox") ?? "Step 3 · Windows Prerequisites & vfox",
            BootstrapStepKind.ApplyBaselines => _localizationService?.GetStringOrFallback("Onboarding_Step_ApplyBaselines", "Step 4 · Scoop Baselines") ?? "Step 4 · Scoop Baselines",
            _ => step.ToString(),
        };

    /// <summary>
    /// Formats an audit record's local timestamp, process role, outcome, and optional error code into a metadata summary.
    /// </summary>
    /// <param name="timestampUtc">UTC event timestamp.</param>
    /// <param name="role">Source process role.</param>
    /// <param name="outcome">Operation outcome status.</param>
    /// <param name="errorCode">Canonical WinRack error code, if non-none.</param>
    /// <returns>Single-line metadata summary string.</returns>
    public static string FormatAuditEntryMeta(
        DateTimeOffset timestampUtc,
        ProcessRole role,
        AuditOutcome outcome,
        WinRackErrorCode errorCode)
    {
        var roleToken = role switch
        {
            ProcessRole.Gui => "GUI",
            ProcessRole.Cli => "CLI",
            ProcessRole.Uac => "UAC",
            _ => role.ToString(),
        };

        var outcomeText = outcome switch
        {
            AuditOutcome.Success => _localizationService?.GetStringOrFallback("AiCli_AuditOutcome_Success", "Success") ?? "Success",
            AuditOutcome.Rejected => _localizationService?.GetStringOrFallback("AiCli_AuditOutcome_Rejected", "Rejected") ?? "Rejected",
            AuditOutcome.Failed => _localizationService?.GetStringOrFallback("AiCli_AuditOutcome_Failed", "Failed") ?? "Failed",
            _ => outcome.ToString(),
        };

        var baseText = $"{timestampUtc.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)} · {roleToken} · {outcomeText}";
        return errorCode == WinRackErrorCode.None
            ? baseText
            : $"{baseText} · {errorCode}";
    }

    /// <summary>
    /// Formats a localized Scoop updates badge label.
    /// </summary>
    /// <param name="count">Updatable package count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatUpdatesBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Updates", $"{count} updates", count)
           ?? $"{count} updates";

    /// <summary>
    /// Formats a localized Scoop buckets badge label.
    /// </summary>
    /// <param name="count">Bucket count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatBucketsBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Buckets", $"{count} buckets", count)
           ?? $"{count} buckets";

    /// <summary>
    /// Formats a localized Scoop bucket manifest count badge label.
    /// </summary>
    /// <param name="count">Manifest count in the bucket.</param>
    /// <returns>Localized manifest count badge text.</returns>
    public static string FormatBucketManifestCount(int count)
        => _localizationService?.FormatOrFallback("AppsBuckets_ManifestCountFormat", $"{count} manifests", count)
           ?? $"{count} manifests";

    /// <summary>
    /// Formats a localized Checkup passed-rules summary pill label.
    /// </summary>
    /// <param name="count">Passed rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupPassBadge(int count)
        => _localizationService?.FormatOrFallback("AppsMaintenance_PassBadgeFormat", $"Passed: {count}", count)
           ?? $"Passed: {count}";

    /// <summary>
    /// Formats a localized Checkup warnings summary pill label.
    /// </summary>
    /// <param name="count">Warning rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupWarningBadge(int count)
        => _localizationService?.FormatOrFallback("AppsMaintenance_WarningBadgeFormat", $"Warnings: {count}", count)
           ?? $"Warnings: {count}";

    /// <summary>
    /// Formats a localized Checkup errors summary pill label.
    /// </summary>
    /// <param name="count">Error rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupErrorBadge(int count)
        => _localizationService?.FormatOrFallback("AppsMaintenance_ErrorBadgeFormat", $"Errors: {count}", count)
           ?? $"Errors: {count}";

    /// <summary>
    /// Formats a localized Checkup dismissed-rules summary pill label.
    /// </summary>
    /// <param name="count">Dismissed rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupDismissedBadge(int count)
        => _localizationService?.FormatOrFallback("AppsMaintenance_DismissedBadgeFormat", $"Dismissed: {count}", count)
           ?? $"Dismissed: {count}";

    /// <summary>
    /// Formats a localized SDK versions count badge label.
    /// </summary>
    /// <param name="count">Installed SDK version count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatVersionsBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Versions", $"{count} versions", count)
           ?? $"{count} versions";

    /// <summary>
    /// Formats a localized short-aliases pill label for an installed SDK version row.
    /// </summary>
    /// <param name="aliasesDisplay">Joined alias names (for example <c>lts · work</c>).</param>
    /// <returns>Localized alias badge text.</returns>
    public static string FormatAliasesBadge(string? aliasesDisplay)
    {
        if (string.IsNullOrWhiteSpace(aliasesDisplay))
        {
            return string.Empty;
        }

        return _localizationService?.FormatOrFallback("Sdks_AliasesBadgeFormat", $"Alias: {aliasesDisplay}", aliasesDisplay)
               ?? $"Alias: {aliasesDisplay}";
    }

    /// <summary>
    /// Formats a zero-based effective <c>PATH</c> directory index into a one-based display prefix (<c>#1</c>).
    /// </summary>
    /// <param name="orderIndex">Zero-based resolution index.</param>
    /// <returns>Formatted one-based rank string.</returns>
    public static string FormatPathOrderIndex(int orderIndex)
        => $"#{orderIndex + 1}";

    /// <summary>
    /// Formats the localized collapsible expander header showing the effective <c>PATH</c> directory count.
    /// </summary>
    /// <param name="count">Number of inspected effective <c>PATH</c> entries.</param>
    /// <returns>Localized expander header text.</returns>
    public static string FormatEffectivePathExpanderHeader(int count)
        => _localizationService?.FormatOrFallback("Sdks_Diagnostics_EffectivePathHeaderFormat", $"View Effective PATH ({count})", count)
           ?? $"View Effective PATH ({count})";

    /// <summary>
    /// Formats a localized broken shortcuts badge label.
    /// </summary>
    /// <param name="count">Broken shortcut count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatBrokenBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Broken", $"{count} broken", count)
           ?? $"{count} broken";

    /// <summary>
    /// Formats a localized environment health findings badge label.
    /// </summary>
    /// <param name="count">Active findings count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatFindingsBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Findings", $"{count} findings", count)
           ?? $"{count} findings";

    /// <summary>
    /// Formats an update version transition label such as <c>→ 14.1.0</c>.
    /// </summary>
    /// <param name="latestVersion">Latest available version from the local catalog.</param>
    /// <returns>Formatted transition string.</returns>
    public static string FormatUpdateArrow(string? latestVersion)
        => string.IsNullOrWhiteSpace(latestVersion) ? string.Empty : $"→ {latestVersion}";

    /// <summary>
    /// Formats a localized post-install prompt message for a recently installed Scoop package.
    /// </summary>
    /// <param name="packageName">Installed package name.</param>
    /// <returns>Localized prompt text.</returns>
    public static string FormatPostInstallPrompt(string? packageName)
        => string.IsNullOrWhiteSpace(packageName)
            ? string.Empty
            : _localizationService?.FormatOrFallback(
                "AppsExplore_PostInstallPrompt",
                $"Installed '{packageName}'. Bind a Win+R alias for instant launching?",
                packageName) ?? $"Installed '{packageName}'. Bind a Win+R alias for instant launching?";

    /// <summary>
    /// Formats a localized row action label for an Explore catalog entry (<c>Reinstall</c> when installed, else <c>Install</c>).
    /// </summary>
    /// <param name="isInstalled">Whether the catalog package is currently installed locally.</param>
    /// <returns>Localized action label.</returns>
    public static string FormatExploreInstallLabel(bool isInstalled)
        => isInstalled
            ? _localizationService?.GetStringOrFallback("AppsExplore_Row_ReinstallButton", "Reinstall") ?? "Reinstall"
            : _localizationService?.GetStringOrFallback("AppsExplore_Row_InstallButton", "Install") ?? "Install";

    /// <summary>
    /// Returns the localized <c>Installed</c> status pill label for Explore catalog rows.
    /// </summary>
    /// <returns>Localized badge text.</returns>
    public static string FormatExploreInstalledBadge()
        => _localizationService?.GetStringOrFallback("AppsExplore_Row_InstalledBadge", "Installed") ?? "Installed";

    /// <summary>
    /// Returns the localized tooltip and accessible label for SDK overflow action buttons.
    /// </summary>
    /// <returns>Localized overflow menu label.</returns>
    public static string FormatSdkMoreActionsTooltip()
        => _localizationService?.GetStringOrFallback("Sdks_MoreActions_Tooltip", "More actions") ?? "More actions";

    /// <summary>
    /// Formats a localized Explore catalog result count label.
    /// </summary>
    /// <param name="count">Matched catalog entry count.</param>
    /// <returns>Localized count summary.</returns>
    public static string FormatCatalogResultsCount(int count)
        => _localizationService?.FormatOrFallback("AppsExplore_ResultsCount", $"{count} packages", count)
           ?? $"{count} packages";

    /// <summary>
    /// Formats a localized Scoop cache file count label.
    /// </summary>
    /// <param name="count">Number of files in Scoop cache directories.</param>
    /// <returns>Localized file count text.</returns>
    public static string FormatCacheFilesCount(int count)
        => _localizationService?.FormatOrFallback("AppsMaintenance_CacheFilesFormat", $"{count} cached file(s)", count)
           ?? $"{count} cached file(s)";

    /// <summary>
    /// Formats a localized Scoop old versions summary label.
    /// </summary>
    /// <param name="dirCount">Old version directory count.</param>
    /// <param name="appCount">Affected app count.</param>
    /// <returns>Localized old versions summary text.</returns>
    public static string FormatOldVersionsSummary(int dirCount, int appCount)
        => _localizationService?.FormatOrFallback(
            "AppsMaintenance_OldVersionsFormat",
            $"{dirCount} old version(s) across {appCount} app(s)",
            dirCount,
            appCount) ?? $"{dirCount} old version(s) across {appCount} app(s)";

    /// <summary>
    /// Formats a filter tab label with an item count suffix.
    /// </summary>
    /// <param name="resourceKey">Localization key for the label.</param>
    /// <param name="fallbackLabel">English fallback label.</param>
    /// <param name="count">Associated item count.</param>
    /// <returns>Formatted pill label such as <c>Updates (3)</c>.</returns>
    public static string FormatFilterCount(string resourceKey, string fallbackLabel, int count)
    {
        var label = _localizationService?.GetStringOrFallback(resourceKey, fallbackLabel) ?? fallbackLabel;
        return $"{label} ({count})";
    }

    /// <summary>
    /// Formats a localized origin pill label for an effective <c>PATH</c> entry.
    /// </summary>
    /// <param name="origin">Classified domain origin.</param>
    /// <returns>Localized origin badge text.</returns>
    public static string FormatPathOrigin(PathEntryOrigin origin)
        => origin switch
        {
            PathEntryOrigin.WinRackRun => _localizationService?.GetStringOrFallback("Sdks_PathOrigin_WinRackRun", "WinRack Run") ?? "WinRack Run",
            PathEntryOrigin.ScoopShims => _localizationService?.GetStringOrFallback("Sdks_PathOrigin_ScoopShims", "Scoop Shims") ?? "Scoop Shims",
            PathEntryOrigin.VfoxManaged => _localizationService?.GetStringOrFallback("Sdks_PathOrigin_VfoxManaged", "vfox") ?? "vfox",
            _ => _localizationService?.GetStringOrFallback("Sdks_PathOrigin_SystemOrUser", "System / User") ?? "System / User",
        };

    /// <summary>
    /// Formats the contextual action button text for a detected <c>PATH</c> shadow conflict.
    /// </summary>
    /// <param name="involvesWinRackRun">Whether the conflict involves WinRack Run shortcuts.</param>
    /// <param name="involvesScoop">Whether the conflict involves Scoop shims.</param>
    /// <param name="involvesVfox">Whether the conflict involves <c>vfox</c>.</param>
    /// <returns>Localized action label matching <c>SdksOverviewViewModel.OpenConflictTargetCommand</c>.</returns>
    public static string FormatConflictActionLabel(bool involvesWinRackRun, bool involvesScoop, bool involvesVfox)
    {
        if (involvesWinRackRun)
        {
            return _localizationService?.GetStringOrFallback("Sdks_Conflict_ActionRun", "Inspect in Run") ?? "Inspect in Run";
        }

        if (involvesScoop && !involvesVfox)
        {
            return _localizationService?.GetStringOrFallback("Sdks_Conflict_ActionApps", "Inspect in Apps") ?? "Inspect in Apps";
        }

        return _localizationService?.GetStringOrFallback("Sdks_Conflict_ActionPathSettings", "PATH Settings") ?? "PATH Settings";
    }

    /// <summary>
    /// Formats a <see cref="ChangeSnapshotEntry"/> target path or registry key for expandable rollback inspection.
    /// </summary>
    /// <param name="kind">Snapshot target kind.</param>
    /// <param name="targetPath">Captured file path, if file-backed.</param>
    /// <param name="registryKey">Captured registry key, if registry-backed.</param>
    /// <param name="valueName">Captured registry value name, if registry-backed.</param>
    /// <returns>Concise display string for the mutated target.</returns>
    public static string FormatSnapshotEntryTarget(
        SnapshotTargetKind kind,
        string? targetPath,
        string? registryKey,
        string? valueName)
    {
        if (kind == SnapshotTargetKind.RegistryValue)
        {
            return string.IsNullOrWhiteSpace(valueName)
                ? registryKey ?? string.Empty
                : $"{registryKey} [{valueName}]";
        }

        return targetPath ?? string.Empty;
    }

    /// <summary>
    /// Formats a localized compact badge label for a <see cref="SnapshotTargetKind"/>.
    /// </summary>
    /// <param name="kind">Snapshot target storage kind.</param>
    /// <returns>Localized short badge text (<c>JSON</c>, <c>YAML</c>, <c>Registry</c>, or <c>Text</c>).</returns>
    public static string FormatSnapshotEntryKind(SnapshotTargetKind kind)
        => kind switch
        {
            SnapshotTargetKind.JsonFile => "JSON",
            SnapshotTargetKind.YamlFile => "YAML",
            SnapshotTargetKind.RegistryValue => _localizationService?.GetStringOrFallback("Settings_SnapshotKind_Registry", "Registry") ?? "Registry",
            SnapshotTargetKind.TextFile => _localizationService?.GetStringOrFallback("Settings_SnapshotKind_Text", "Text") ?? "Text",
            _ => kind.ToString(),
        };

    /// <summary>
    /// Formats a localized single-app update CTA label targeting <paramref name="latestVersion"/>.
    /// </summary>
    /// <param name="latestVersion">Latest available local catalog version.</param>
    /// <returns>Localized label such as <c>Update to 26.07</c>.</returns>
    public static string FormatUpdateToVersion(string? latestVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion))
        {
            return _localizationService?.GetStringOrFallback("AppsInstalledDetailUpdateButton.Content", "Update") ?? "Update";
        }

        return _localizationService?.FormatOrFallback("AppsInstalled_UpdateToFormat", $"Update to {latestVersion}", latestVersion)
               ?? $"Update to {latestVersion}";
    }

    /// <summary>
    /// Formats a localized bulk-update CTA label displaying the pending update count.
    /// </summary>
    /// <param name="count">Number of updatable Scoop packages.</param>
    /// <returns>Localized label such as <c>Update All (3)</c>.</returns>
    public static string FormatUpdateAllLabel(int count)
        => _localizationService?.FormatOrFallback("AppsInstalled_UpdateAllFormat", $"Update All ({count})", count)
           ?? $"Update All ({count})";

    /// <summary>
    /// Formats a localized batch-install label for missing optional terminal kit components.
    /// </summary>
    /// <param name="missingCount">Number of missing kit components.</param>
    /// <returns>Localized CTA label such as <c>Install All (3)</c>.</returns>
    public static string FormatMissingKitLabel(int missingCount)
        => _localizationService?.FormatOrFallback("Terminal_Kit_InstallMissingFormat", $"Install All ({missingCount})", missingCount)
           ?? $"Install All ({missingCount})";

    /// <summary>
    /// Formats a localized synchronization badge label for a proxy engine target.
    /// </summary>
    /// <param name="isSynced">Whether the engine matches WinRack's unified proxy preference.</param>
    /// <returns>Localized <c>Synced</c> or <c>Pending sync</c> badge text.</returns>
    public static string FormatProxySyncBadge(bool isSynced)
        => isSynced
            ? _localizationService?.GetStringOrFallback("Settings_Proxy_SyncedBadge", "Synced with WinRack") ?? "Synced with WinRack"
            : _localizationService?.GetStringOrFallback("Settings_Proxy_PendingSyncBadge", "Pending sync") ?? "Pending sync";

    /// <summary>
    /// Formats a localized status badge for Windows Terminal detection in onboarding.
    /// </summary>
    /// <param name="installed">Whether Windows Terminal was detected.</param>
    /// <returns>Localized installed or missing badge label.</returns>
    public static string FormatOnboardingWtBadge(bool installed)
        => installed
            ? _localizationService?.GetStringOrFallback("Onboarding_Step1_WtInstalledBadge", "Installed") ?? "Installed"
            : _localizationService?.GetStringOrFallback("Onboarding_Step1_WtMissingBadge", "Not installed") ?? "Not installed";

    /// <summary>
    /// Formats a localized status badge for PowerShell 7 detection in onboarding.
    /// </summary>
    /// <param name="installed">Whether PowerShell 7 was detected.</param>
    /// <param name="version">Detected PowerShell 7 version text, if available.</param>
    /// <returns>Localized installed-version or legacy-5.1 badge label.</returns>
    public static string FormatOnboardingPwshBadge(bool installed, string? version)
    {
        if (!installed)
        {
            return _localizationService?.GetStringOrFallback("Onboarding_Step1_PwshMissingBadge", "Windows PowerShell 5.1 only")
                   ?? "Windows PowerShell 5.1 only";
        }

        return string.IsNullOrWhiteSpace(version)
            ? _localizationService?.GetStringOrFallback("Onboarding_Step1_PwshInstalledBadge", "Installed") ?? "Installed"
            : _localizationService?.FormatOrFallback("Onboarding_Step1_PwshVersionFormat", $"Installed v{version}", version)
              ?? $"Installed v{version}";
    }

    /// <summary>
    /// Formats a localized badge count showing selected optional terminal kit components (<c>X / 5</c>).
    /// </summary>
    /// <param name="selectedCount">Number of selected kit items.</param>
    /// <returns>Localized count summary.</returns>
    public static string FormatOnboardingKitSelectedCount(int selectedCount)
        => _localizationService?.FormatOrFallback(
            "Onboarding_Step4_KitSelectedCountFormat",
            $"{selectedCount} / 5 selected",
            selectedCount) ?? $"{selectedCount} / 5 selected";

    /// <summary>
    /// Formats the toggle-all button label for the 5-item optional terminal kit in onboarding.
    /// </summary>
    /// <param name="allSelected">Whether all 5 kit items are currently selected.</param>
    /// <returns>Localized select-all or deselect-all label.</returns>
    public static string FormatOnboardingToggleAllKitLabel(bool allSelected)
        => allSelected
            ? _localizationService?.GetStringOrFallback("Onboarding_Step4_KitClearAll", "Deselect all") ?? "Deselect all"
            : _localizationService?.GetStringOrFallback("Onboarding_Step4_KitSelectAll", "Select all 5") ?? "Select all 5";

    /// <summary>
    /// Formats a localized status badge label for an <see cref="OccupiedAppUpdateStage"/> row state.
    /// </summary>
    /// <param name="stage">Current occupied-app update stage.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatOccupiedUpdateStage(OccupiedAppUpdateStage stage)
        => stage switch
        {
            OccupiedAppUpdateStage.Pending => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StagePending", "Running") ?? "Running",
            OccupiedAppUpdateStage.Working => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StageWorking", "Updating") ?? "Updating",
            OccupiedAppUpdateStage.AwaitingForceKillConfirmation => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StageAwaitingConfirm", "Needs confirmation") ?? "Needs confirmation",
            OccupiedAppUpdateStage.Succeeded => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StageSucceeded", "Updated") ?? "Updated",
            OccupiedAppUpdateStage.Skipped => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StageSkipped", "Skipped") ?? "Skipped",
            OccupiedAppUpdateStage.Failed => _localizationService?.GetStringOrFallback("Dialog_RunningUpdate_StageFailed", "Failed") ?? "Failed",
            _ => stage.ToString(),
        };

    /// <summary>
    /// Formats a clean optional subtitle for an installed vfox SDK version row by stripping raw CLI tree-drawing
    /// characters and hiding labels that merely repeat the version number or active-global marker.
    /// </summary>
    /// <param name="rawLabel">Raw trimmed CLI label captured from <c>vfox ls</c>.</param>
    /// <param name="version">Normalized SDK version already displayed as the primary row title.</param>
    /// <returns>Cleaned extra metadata text, or <see cref="string.Empty"/> when nothing meaningful remains.</returns>
    public static string FormatSdkVersionSubtitle(string? rawLabel, string? version)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return string.Empty;
        }

        var cleaned = rawLabel.TrimStart(SdkTreePrefixChars).Trim();
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var normalizedVersion = (version ?? string.Empty).Trim();
        if (normalizedVersion.Length == 0)
        {
            return cleaned;
        }

        var withoutLeadingV = cleaned.StartsWith('v') || cleaned.StartsWith('V')
            ? cleaned[1..]
            : cleaned;
        if (string.Equals(cleaned, normalizedVersion, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(withoutLeadingV, normalizedVersion, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        // Suppress redundant active-marker suffixes because the row already renders a localized Global pill.
        string? remainder = null;
        if (cleaned.StartsWith(normalizedVersion, StringComparison.OrdinalIgnoreCase))
        {
            remainder = cleaned[normalizedVersion.Length..].Trim();
        }
        else if (withoutLeadingV.StartsWith(normalizedVersion, StringComparison.OrdinalIgnoreCase))
        {
            remainder = withoutLeadingV[normalizedVersion.Length..].Trim();
        }

        if (remainder is not null &&
            (string.Equals(remainder, "<- current", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(remainder, "(current)", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(remainder, "(global)", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(remainder, "[global]", StringComparison.OrdinalIgnoreCase)))
        {
            return string.Empty;
        }

        return cleaned;
    }

    /// <summary>
    /// Formats the localized action button label for dismissing or restoring a baseline Checkup rule.
    /// </summary>
    /// <param name="isDismissed">Whether the rule is currently dismissed.</param>
    /// <returns>Localized <c>Restore</c> when dismissed, or <c>Ignore</c> when active.</returns>
    public static string FormatCheckupDismissLabel(bool isDismissed)
        => isDismissed
            ? _localizationService?.GetStringOrFallback("AppsMaintenance_Rule_Restore", "Restore") ?? "Restore"
            : _localizationService?.GetStringOrFallback("AppsMaintenance_Rule_Ignore", "Ignore") ?? "Ignore";

    /// <summary>
    /// Formats a localized badge showing how many installed SDKs have an active global version.
    /// </summary>
    /// <param name="activeCount">Number of globally active SDKs.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatActiveGlobalSdksBadge(int activeCount)
        => _localizationService?.FormatOrFallback("Overview_Badge_GlobalSdks", $"{activeCount} active global", activeCount)
           ?? $"{activeCount} active global";

    /// <summary>
    /// Formats a localized badge showing active PATH shadow conflicts.
    /// </summary>
    /// <param name="count">Active non-ignored PATH conflict count.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatPathConflictsBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_PathConflicts", $"{count} PATH shadow(s)", count)
           ?? $"{count} PATH shadow(s)";

    /// <summary>
    /// Formats a localized badge showing pending Checkup baseline reminders.
    /// </summary>
    /// <param name="count">Pending Checkup warning/error count.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatBaselinesBadge(int count)
        => _localizationService?.FormatOrFallback("Overview_Badge_Baselines", $"{count} baseline alert(s)", count)
           ?? $"{count} baseline alert(s)";

    /// <summary>
    /// Formats a localized section heading with the updatable Scoop app count.
    /// </summary>
    /// <param name="count">Regular updatable Scoop app count.</param>
    /// <returns>Localized heading string.</returns>
    public static string FormatUpdatableSectionHeading(int count)
        => _localizationService?.FormatOrFallback("Overview_UpdatableApps_HeadingFormat", $"Updatable Scoop Apps ({count})", count)
           ?? $"Updatable Scoop Apps ({count})";

    /// <summary>
    /// Formats a version transition label (<c>old → new</c>) for updatable Scoop app rows.
    /// </summary>
    /// <param name="currentVersion">Currently installed version.</param>
    /// <param name="latestVersion">Latest catalog version.</param>
    /// <returns>Concise version arrow string.</returns>
    public static string FormatVersionTransition(string? currentVersion, string? latestVersion)
        => string.IsNullOrWhiteSpace(latestVersion)
            ? currentVersion ?? string.Empty
            : $"{currentVersion} → {latestVersion}";

    /// <summary>
    /// Builds a deterministic UI Automation identifier combining a stable control prefix with a sanitized item key.
    /// </summary>
    /// <param name="prefix">Stable control prefix (for example <c>OverviewSdkCombo</c>).</param>
    /// <param name="rawKey">Item key such as a package name, SDK name, or rule identifier.</param>
    /// <returns>Sanitized alphanumeric-and-underscore automation identifier.</returns>
    public static string FormatAutomationId(string prefix, string? rawKey)
        => $"{prefix}_{SanitizeAutomationToken(rawKey)}";

    /// <summary>
    /// Builds a deterministic UI Automation identifier combining a stable prefix with two sanitized item keys.
    /// </summary>
    /// <param name="prefix">Stable control prefix.</param>
    /// <param name="primaryKey">Primary key segment (for example bucket or SDK name).</param>
    /// <param name="secondaryKey">Secondary key segment (for example package name or version).</param>
    /// <returns>Sanitized alphanumeric-and-underscore automation identifier.</returns>
    public static string FormatAutomationId(string prefix, string? primaryKey, string? secondaryKey)
        => $"{prefix}_{SanitizeAutomationToken(primaryKey)}_{SanitizeAutomationToken(secondaryKey)}";

    /// <summary>
    /// Builds a locale-independent UI Automation identifier for an overview attention item action button.
    /// </summary>
    /// <param name="targetPage">Destination navigation page.</param>
    /// <param name="severity">Attention item severity.</param>
    /// <returns>Deterministic ASCII automation identifier.</returns>
    public static string FormatAttentionAutomationId(AppPageKey targetPage, OverviewAttentionSeverity severity)
        => $"OverviewAttentionAction_{targetPage}_{severity}";

    /// <summary>
    /// Builds a deterministic UI Automation identifier for a <c>vfox doctor</c> finding row action button.
    /// </summary>
    /// <param name="prefix">Stable control prefix (for example <c>SdksDoctorMuteRun</c>).</param>
    /// <param name="code">Diagnostic finding code.</param>
    /// <param name="sdkName">Optional affected SDK name.</param>
    /// <param name="version">Optional affected SDK version.</param>
    /// <returns>Sanitized alphanumeric-and-underscore automation identifier.</returns>
    public static string FormatDoctorIssueAutomationId(string prefix, string? code, string? sdkName, string? version)
    {
        var baseId = FormatAutomationId(prefix, code);
        if (string.IsNullOrWhiteSpace(sdkName))
        {
            return baseId;
        }

        return string.IsNullOrWhiteSpace(version)
            ? $"{baseId}_{SanitizeAutomationToken(sdkName)}"
            : $"{baseId}_{SanitizeAutomationToken(sdkName)}_{SanitizeAutomationToken(version)}";
    }

    /// <summary>
    /// Formats the localized button text showing how many one-shot <c>vfox doctor --ignore</c> filters are active.
    /// </summary>
    /// <param name="count">Active session ignore selector count.</param>
    /// <returns>Localized action label.</returns>
    public static string FormatClearSessionIgnoresLabel(int count)
        => _localizationService?.FormatOrFallback(
               "Sdks_Diagnostics_ClearSessionIgnoresFormat",
               $"Clear temporary ignores ({count})",
               count)
           ?? $"Clear temporary ignores ({count})";

    private static string SanitizeAutomationToken(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return "Item";
        }

        Span<char> buffer = rawKey.Length <= 64 ? stackalloc char[rawKey.Length] : new char[rawKey.Length];
        var written = 0;
        var lastWasUnderscore = false;
        foreach (var ch in rawKey)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                buffer[written++] = ch;
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore && written > 0)
            {
                buffer[written++] = '_';
                lastWasUnderscore = true;
            }
        }

        while (written > 0 && buffer[written - 1] == '_')
        {
            written--;
        }

        return written == 0 ? "Item" : new string(buffer[..written]);
    }
}
