using System.Globalization;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChonkyBird.WinRack.App.Views;

/// <summary>
/// Pure, compile-time safe static helpers consumed by WinUI 3 <c>{x:Bind}</c> expressions.
/// </summary>
public static class ViewBindHelpers
{
    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="value"/> is <see langword="true"/>;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="value">Boolean state.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenTrue(bool value)
        => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when neither loading nor populated with results;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="isLoading">Whether an asynchronous search or load is in progress.</param>
    /// <param name="hasResults">Whether results are currently available.</param>
    /// <returns><see cref="Visibility.Visible"/> only for a settled empty state.</returns>
    public static Visibility VisibleWhenNotLoadingAndEmpty(bool isLoading, bool hasResults)
        => !isLoading && !hasResults ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Collapsed"/> when <paramref name="value"/> is <see langword="true"/>;
    /// otherwise <see cref="Visibility.Visible"/>.
    /// </summary>
    /// <param name="value">Boolean state.</param>
    /// <returns>Corresponding inverted XAML visibility value.</returns>
    public static Visibility CollapsedWhenTrue(bool value)
        => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="text"/> is neither empty nor whitespace;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="text">Text to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenNonEmpty(string? text)
        => string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="value"/> is not <see langword="null"/>;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="value">Object reference to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenNotNull(object? value)
        => value is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="count"/> is greater than zero;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="count">Collection or item count.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenPositive(int count)
        => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="text"/> is neither empty nor whitespace.
    /// </summary>
    /// <param name="text">Text to inspect.</param>
    /// <returns><see langword="true"/> when non-empty; otherwise <see langword="false"/>.</returns>
    public static bool HasText(string? text)
        => !string.IsNullOrWhiteSpace(text);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> is not <see langword="null"/>.
    /// </summary>
    /// <param name="value">Object reference to inspect.</param>
    /// <returns><see langword="true"/> when non-null; otherwise <see langword="false"/>.</returns>
    public static bool IsNotNull(object? value)
        => value is not null;

    /// <summary>
    /// Returns the logical negation of <paramref name="value"/>.
    /// </summary>
    /// <param name="value">Input boolean value.</param>
    /// <returns>Negated value.</returns>
    public static bool Negate(bool value) => !value;

    /// <summary>
    /// Determines whether the task drawer bar should be displayed for the given state flags.
    /// </summary>
    /// <param name="isVisible">Explicit drawer bar visibility flag.</param>
    /// <param name="isRunning">Whether a task is actively running.</param>
    /// <param name="isExpanded">Whether the drawer log panel is expanded.</param>
    /// <returns><see cref="Visibility.Visible"/> when visible, running, or expanded; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility IsDrawerVisible(bool isVisible, bool isRunning, bool isExpanded)
        => isVisible || isRunning || isExpanded ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Formats a task log entry into a timestamped single-line display string.
    /// </summary>
    /// <param name="entry">Task log entry.</param>
    /// <returns>Formatted local timestamp and log text.</returns>
    public static string FormatLogLine(TaskLogEntry? entry)
        => entry is null ? string.Empty : $"[{entry.TimestampUtc.ToLocalTime():HH:mm:ss}] {entry.Text}";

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
    /// Maps a Checkup rule severity onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="severity">Evaluated Checkup severity.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string SeverityGlyph(CheckupSeverity severity) => severity switch
    {
        CheckupSeverity.Pass => "\uE73E",
        CheckupSeverity.Info => "\uE946",
        CheckupSeverity.Warning => "\uE7BA",
        CheckupSeverity.Error => "\uEA39",
        CheckupSeverity.PolicyLocked => "\uE72E",
        CheckupSeverity.Dismissed => "\uE711",
        _ => "\uE946",
    };

    /// <summary>
    /// Maps a <see cref="TaskExecutionState"/> onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="state">Task execution state.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string TaskStateGlyph(TaskExecutionState state) => state switch
    {
        TaskExecutionState.Running => "\uE895",
        TaskExecutionState.Succeeded => "\uE73E",
        TaskExecutionState.Failed => "\uEA39",
        TaskExecutionState.Cancelled => "\uE711",
        _ => "\uE946",
    };

    /// <summary>
    /// Determines whether an automatic remediation action is currently actionable for a Checkup rule item.
    /// </summary>
    /// <param name="item">Evaluated Checkup item.</param>
    /// <returns><see langword="true"/> when auto-fix is enabled and applicable; otherwise <see langword="false"/>.</returns>
    public static bool CanAutoFixCheckupItem(CheckupItemResult? item)
        => item is not null
           && item.CanAutoFix
           && !item.IsDismissed
           && item.Severity != CheckupSeverity.Pass
           && item.Severity != CheckupSeverity.PolicyLocked;

    /// <summary>
    /// Determines whether an automatic remediation action is currently actionable for a Checkup rule state.
    /// </summary>
    /// <param name="canAutoFix">Whether auto-fix is supported for the rule.</param>
    /// <param name="isDismissed">Whether the rule is currently dismissed.</param>
    /// <param name="severity">Current rule evaluation severity.</param>
    /// <returns><see langword="true"/> when auto-fix is enabled and applicable; otherwise <see langword="false"/>.</returns>
    public static bool CanAutoFixRule(bool canAutoFix, bool isDismissed, CheckupSeverity severity)
        => canAutoFix
           && !isDismissed
           && severity != CheckupSeverity.Pass
           && severity != CheckupSeverity.PolicyLocked;

    /// <summary>
    /// Returns a localized display label for a Scoop installation scope.
    /// </summary>
    /// <param name="scope">Scoop package scope.</param>
    /// <returns>Localized <c>Global</c> or <c>User</c> label.</returns>
    public static string FormatScopeTag(ScoopScope scope)
    {
        var localization = TryGetLocalizationService();
        return scope == ScoopScope.Global
            ? localization?.GetStringOrFallback("AppsInstalled_Scope_Global", "Global") ?? "Global"
            : localization?.GetStringOrFallback("AppsInstalled_Scope_User", "User") ?? "User";
    }

    /// <summary>
    /// Formats snapshot creation timestamp, trigger domain, and entry count for display.
    /// </summary>
    /// <param name="snapshot">Change journal snapshot.</param>
    /// <returns>Concise single-line metadata summary.</returns>
    public static string FormatSnapshotMetadata(ChangeSnapshot? snapshot)
        => snapshot is null
            ? string.Empty
            : FormatSnapshotSummary(snapshot.CreatedAtUtc, snapshot.Trigger, snapshot.Entries.Count);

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
    {
        var localization = TryGetLocalizationService();
        return trigger switch
        {
            ChangeTrigger.CheckupBaseline => localization?.GetStringOrFallback("Settings_Trigger_CheckupBaseline", "Checkup Baseline") ?? "Checkup Baseline",
            ChangeTrigger.Settings => localization?.GetStringOrFallback("Settings_Trigger_Settings", "Settings") ?? "Settings",
            ChangeTrigger.VfoxConfig => localization?.GetStringOrFallback("Settings_Trigger_VfoxConfig", "vfox Config") ?? "vfox Config",
            ChangeTrigger.LauncherRegistry => localization?.GetStringOrFallback("Settings_Trigger_LauncherRegistry", "Launcher Registry") ?? "Launcher Registry",
            ChangeTrigger.PowerShellProfile => localization?.GetStringOrFallback("Settings_Trigger_PowerShellProfile", "PowerShell $PROFILE") ?? "PowerShell $PROFILE",
            ChangeTrigger.TerminalConfig => localization?.GetStringOrFallback("Settings_Trigger_TerminalConfig", "Terminal Config") ?? "Terminal Config",
            ChangeTrigger.UnifiedProxySync => localization?.GetStringOrFallback("Settings_Trigger_UnifiedProxySync", "Unified Proxy Sync") ?? "Unified Proxy Sync",
            _ => trigger.ToString(),
        };
    }

    private static ILocalizationService? TryGetLocalizationService()
        => (Application.Current as App)?.Services.GetService<ILocalizationService>();

    /// <summary>
    /// Determines whether the manual update check result permits opening a newer release link.
    /// </summary>
    /// <param name="result">Latest update check result.</param>
    /// <returns><see cref="Visibility.Visible"/> when an update is available; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenUpdateAvailable(UpdateCheckResult? result)
        => result?.IsUpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Determines whether the manual update check result permits opening a newer release link.
    /// </summary>
    /// <param name="result">Latest update check result.</param>
    /// <returns><see langword="true"/> when an update is available; otherwise <see langword="false"/>.</returns>
    public static bool CanOpenReleaseLink(UpdateCheckResult? result)
        => result?.IsUpdateAvailable == true;

    /// <summary>
    /// Maps a <see cref="VfoxDoctorSeverity"/> level onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="severity">Evaluated vfox doctor diagnostic severity.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string DoctorSeverityGlyph(VfoxDoctorSeverity severity) => severity switch
    {
        VfoxDoctorSeverity.Ok => "\uE73E",
        VfoxDoctorSeverity.Info => "\uE946",
        VfoxDoctorSeverity.Warning => "\uE7BA",
        VfoxDoctorSeverity.Error => "\uEA39",
        _ => "\uE946",
    };

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when a <c>vfox doctor</c> finding represents actionable SDK drift
    /// with both SDK name and version populated.
    /// </summary>
    /// <param name="isSdkDrift">Whether the finding flags <c>sdk.drift</c>.</param>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Target SDK version.</param>
    /// <returns><see cref="Visibility.Visible"/> when reinstallable; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenDoctorReinstallable(bool isSdkDrift, string? sdkName, string? version)
        => isSdkDrift && !string.IsNullOrWhiteSpace(sdkName) && !string.IsNullOrWhiteSpace(version)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an arbitrary bound object is <see langword="null"/>.
    /// </summary>
    /// <param name="value">Nullable bound reference.</param>
    /// <returns><see cref="Visibility.Visible"/> when null; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenNull(object? value)
        => value is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="count"/> equals zero;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="count">Collection item count.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenZero(int count)
        => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Maps <c>winrack.exe</c> readiness status onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="isReady">Whether headless CLI readiness checks passed.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string CliStatusGlyph(bool isReady)
        => isReady ? "\uE73E" : "\uE7BA";

    /// <summary>
    /// Maps a <see cref="BootstrapStepStatus"/> outcome onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="status">Bootstrap step execution outcome.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string BootstrapStepStatusGlyph(BootstrapStepStatus status) => status switch
    {
        BootstrapStepStatus.Succeeded => "\uE73E",
        BootstrapStepStatus.Skipped => "\uE72A",
        BootstrapStepStatus.Degraded => "\uE7BA",
        BootstrapStepStatus.Failed => "\uEA39",
        _ => "\uE946",
    };

    /// <summary>
    /// Resolves a localized display title for a <see cref="BootstrapStepKind"/> phase.
    /// </summary>
    /// <param name="step">Cold-start bootstrap step kind.</param>
    /// <returns>Localized step heading.</returns>
    public static string BootstrapStepLabel(BootstrapStepKind step)
    {
        var localization = TryGetLocalizationService();
        return step switch
        {
            BootstrapStepKind.ProxySetup => localization?.GetStringOrFallback("Onboarding_Step_ProxySetup", "Step 1 · Transient Proxy") ?? "Step 1 · Transient Proxy",
            BootstrapStepKind.InstallScoop => localization?.GetStringOrFallback("Onboarding_Step_InstallScoop", "Step 2 · Scoop Environment") ?? "Step 2 · Scoop Environment",
            BootstrapStepKind.PrerequisitesAndVfox => localization?.GetStringOrFallback("Onboarding_Step_PrerequisitesAndVfox", "Step 3 · Windows Prerequisites & vfox") ?? "Step 3 · Windows Prerequisites & vfox",
            BootstrapStepKind.ApplyBaselines => localization?.GetStringOrFallback("Onboarding_Step_ApplyBaselines", "Step 4 · Scoop Baselines") ?? "Step 4 · Scoop Baselines",
            _ => step.ToString(),
        };
    }

    /// <summary>
    /// Maps an <see cref="AuditOutcome"/> value onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="outcome">Audit entry execution outcome.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string AuditOutcomeGlyph(AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => "\uE73E",
        AuditOutcome.Rejected => "\uE7BA",
        AuditOutcome.Failed => "\uEA39",
        _ => "\uE946",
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

        var localization = TryGetLocalizationService();
        var outcomeText = outcome switch
        {
            AuditOutcome.Success => localization?.GetStringOrFallback("AiCli_AuditOutcome_Success", "Success") ?? "Success",
            AuditOutcome.Rejected => localization?.GetStringOrFallback("AiCli_AuditOutcome_Rejected", "Rejected") ?? "Rejected",
            AuditOutcome.Failed => localization?.GetStringOrFallback("AiCli_AuditOutcome_Failed", "Failed") ?? "Failed",
            _ => outcome.ToString(),
        };

        var baseText = $"{timestampUtc.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)} · {roleToken} · {outcomeText}";
        return errorCode == WinRackErrorCode.None
            ? baseText
            : $"{baseText} · {errorCode}";
    }

    /// <summary>
    /// Maps an <see cref="OverviewAttentionSeverity"/> onto a Segoe Fluent Icons glyph codepoint.
    /// </summary>
    /// <param name="severity">Overview attention item severity.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string AttentionSeverityGlyph(OverviewAttentionSeverity severity) => severity switch
    {
        OverviewAttentionSeverity.Error => "\uEA39",
        OverviewAttentionSeverity.Warning => "\uE7BA",
        _ => "\uE946",
    };

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="severity"/> is <see cref="OverviewAttentionSeverity.Error"/>.
    /// </summary>
    /// <param name="severity">Overview attention item severity.</param>
    /// <returns>Visibility state.</returns>
    public static Visibility VisibleWhenAttentionError(OverviewAttentionSeverity severity)
        => severity == OverviewAttentionSeverity.Error ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="severity"/> is <see cref="OverviewAttentionSeverity.Warning"/>.
    /// </summary>
    /// <param name="severity">Overview attention item severity.</param>
    /// <returns>Visibility state.</returns>
    public static Visibility VisibleWhenAttentionWarning(OverviewAttentionSeverity severity)
        => severity == OverviewAttentionSeverity.Warning ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="severity"/> is informational.
    /// </summary>
    /// <param name="severity">Overview attention item severity.</param>
    /// <returns>Visibility state.</returns>
    public static Visibility VisibleWhenAttentionInfo(OverviewAttentionSeverity severity)
        => severity is not (OverviewAttentionSeverity.Error or OverviewAttentionSeverity.Warning)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// Maps an infrastructure readiness pair onto a <see cref="Controls.StatusPillTone"/>.
    /// </summary>
    /// <param name="isReady">Whether the tool is installed and ready.</param>
    /// <param name="isMissing">Whether the tool is confirmed missing.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone InfraPillTone(bool isReady, bool isMissing)
    {
        if (isReady)
        {
            return Controls.StatusPillTone.Success;
        }

        return isMissing ? Controls.StatusPillTone.Warning : Controls.StatusPillTone.Neutral;
    }

    /// <summary>
    /// Maps a boolean ready flag onto <see cref="Controls.StatusPillTone.Success"/> or <see cref="Controls.StatusPillTone.Neutral"/>.
    /// </summary>
    /// <param name="isReady">Readiness flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone ReadyOrNeutralTone(bool isReady)
        => isReady ? Controls.StatusPillTone.Success : Controls.StatusPillTone.Neutral;

    /// <summary>
    /// Maps a boolean aligned/healthy flag onto <see cref="Controls.StatusPillTone.Success"/> or <see cref="Controls.StatusPillTone.Warning"/>.
    /// </summary>
    /// <param name="isSuccess">Healthy or aligned flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone SuccessOrWarningTone(bool isSuccess)
        => isSuccess ? Controls.StatusPillTone.Success : Controls.StatusPillTone.Warning;

    /// <summary>
    /// Maps a boolean healthy flag onto <see cref="Controls.StatusPillTone.Success"/> or <see cref="Controls.StatusPillTone.Danger"/>.
    /// </summary>
    /// <param name="isHealthy">Healthy flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone SuccessOrDangerTone(bool isHealthy)
        => isHealthy ? Controls.StatusPillTone.Success : Controls.StatusPillTone.Danger;

    /// <summary>
    /// Maps a nullable <see cref="RunShortcutItem"/> onto its semantic health pill tone without relying on XAML enum fallback conversion.
    /// </summary>
    /// <param name="shortcut">Selected shortcut, or <see langword="null"/> when none is selected.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone ShortcutHealthTone(RunShortcutItem? shortcut)
        => shortcut is null
            ? Controls.StatusPillTone.Neutral
            : SuccessOrDangerTone(shortcut.IsHealthy);

    /// <summary>
    /// Maps a WinRackMcp CLI security tier onto a <see cref="Controls.StatusPillTone"/>.
    /// </summary>
    /// <param name="level">Security tier level.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static Controls.StatusPillTone TierTone(HeadlessRiskLevel level) => level switch
    {
        HeadlessRiskLevel.L0ReadOnly => Controls.StatusPillTone.Success,
        HeadlessRiskLevel.L1SafeLaunch => Controls.StatusPillTone.Accent,
        HeadlessRiskLevel.L2GuardedWrite => Controls.StatusPillTone.Warning,
        _ => Controls.StatusPillTone.Danger,
    };

    /// <summary>
    /// Formats a ratio pair such as passing Checkup rules over total active rules.
    /// </summary>
    /// <param name="passed">Passing count.</param>
    /// <param name="total">Total count.</param>
    /// <returns>Formatted ratio string (<c>passed / total</c>).</returns>
    public static string FormatRatio(int passed, int total)
        => total <= 0 ? "—" : $"{passed} / {total}";

    /// <summary>
    /// Formats a localized Scoop updates badge label.
    /// </summary>
    /// <param name="count">Updatable package count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatUpdatesBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Updates", $"{count} updates", count)
           ?? $"{count} updates";

    /// <summary>
    /// Formats a localized Scoop buckets badge label.
    /// </summary>
    /// <param name="count">Bucket count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatBucketsBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Buckets", $"{count} buckets", count)
           ?? $"{count} buckets";

    /// <summary>
    /// Formats a localized Scoop bucket manifest count badge label.
    /// </summary>
    /// <param name="count">Manifest count in the bucket.</param>
    /// <returns>Localized manifest count badge text.</returns>
    public static string FormatBucketManifestCount(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsBuckets_ManifestCountFormat", $"{count} manifests", count)
           ?? $"{count} manifests";

    /// <summary>
    /// Formats a localized Checkup passed-rules summary pill label.
    /// </summary>
    /// <param name="count">Passed rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupPassBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsMaintenance_PassBadgeFormat", $"Passed: {count}", count)
           ?? $"Passed: {count}";

    /// <summary>
    /// Formats a localized Checkup warnings summary pill label.
    /// </summary>
    /// <param name="count">Warning rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupWarningBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsMaintenance_WarningBadgeFormat", $"Warnings: {count}", count)
           ?? $"Warnings: {count}";

    /// <summary>
    /// Formats a localized Checkup errors summary pill label.
    /// </summary>
    /// <param name="count">Error rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupErrorBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsMaintenance_ErrorBadgeFormat", $"Errors: {count}", count)
           ?? $"Errors: {count}";

    /// <summary>
    /// Formats a localized Checkup dismissed-rules summary pill label.
    /// </summary>
    /// <param name="count">Dismissed rule count.</param>
    /// <returns>Localized summary pill text.</returns>
    public static string FormatCheckupDismissedBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsMaintenance_DismissedBadgeFormat", $"Dismissed: {count}", count)
           ?? $"Dismissed: {count}";

    /// <summary>
    /// Formats a localized SDK versions count badge label.
    /// </summary>
    /// <param name="count">Installed SDK version count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatVersionsBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Versions", $"{count} versions", count)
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

        return TryGetLocalizationService()?.FormatOrFallback("Sdks_AliasesBadgeFormat", $"Alias: {aliasesDisplay}", aliasesDisplay)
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
        => TryGetLocalizationService()?.FormatOrFallback("Sdks_Diagnostics_EffectivePathHeaderFormat", $"View Effective PATH ({count})", count)
           ?? $"View Effective PATH ({count})";

    /// <summary>
    /// Formats a localized broken shortcuts badge label.
    /// </summary>
    /// <param name="count">Broken shortcut count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatBrokenBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Broken", $"{count} broken", count)
           ?? $"{count} broken";

    /// <summary>
    /// Formats a localized healthy shortcuts badge label.
    /// </summary>
    /// <param name="count">Healthy shortcut count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatHealthyBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Healthy", $"{count} healthy", count)
           ?? $"{count} healthy";

    /// <summary>
    /// Formats a localized environment health findings badge label.
    /// </summary>
    /// <param name="count">Active findings count.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatFindingsBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Findings", $"{count} findings", count)
           ?? $"{count} findings";

    /// <summary>
    /// Returns <see cref="Visibility.Collapsed"/> when <paramref name="text"/> is non-empty;
    /// otherwise <see cref="Visibility.Visible"/>.
    /// </summary>
    /// <param name="text">Text to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility CollapsedWhenNonEmpty(string? text)
        => string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="isExpanded"/> is <see langword="true"/>
    /// and <paramref name="text"/> is non-empty.
    /// </summary>
    /// <param name="isExpanded">Whether the host drawer is expanded.</param>
    /// <param name="text">Text to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenExpandedAndHasText(bool isExpanded, string? text)
        => isExpanded && !string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="isExpanded"/> is <see langword="true"/>
    /// and <paramref name="count"/> is greater than zero.
    /// </summary>
    /// <param name="isExpanded">Whether the host drawer is expanded.</param>
    /// <param name="count">Count value.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenExpandedAndPositive(bool isExpanded, int count)
        => isExpanded && count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="count"/> is greater than zero.
    /// </summary>
    /// <param name="count">Collection or item count.</param>
    /// <returns><see langword="true"/> when positive; otherwise <see langword="false"/>.</returns>
    public static bool IsPositive(int count)
        => count > 0;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when both <paramref name="first"/> and <paramref name="second"/> are <see langword="true"/>.
    /// </summary>
    /// <param name="first">First boolean condition.</param>
    /// <param name="second">Second boolean condition.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenBothTrue(bool first, bool second)
        => first && second ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when at least one of the supplied boolean flags is <see langword="true"/>.
    /// </summary>
    /// <param name="first">First condition.</param>
    /// <param name="second">Second condition.</param>
    /// <param name="third">Third condition.</param>
    /// <param name="fourth">Fourth condition.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenAnyTrue(bool first, bool second, bool third, bool fourth)
        => first || second || third || fourth ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when either <paramref name="first"/> or <paramref name="second"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="first">First boolean condition.</param>
    /// <param name="second">Second boolean condition.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenAnyTrue(bool first, bool second)
        => first || second ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when a remote SDK version carries a non-empty release note
    /// other than an <c>LTS</c> tag (which uses a dedicated accent badge).
    /// </summary>
    /// <param name="note">Optional release note text.</param>
    /// <param name="isLts">Whether the note represents an <c>LTS</c> release.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenNonLtsNote(string? note, bool isLts)
        => !isLts && !string.IsNullOrWhiteSpace(note) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="isExpanded"/> is <see langword="true"/>,
    /// <paramref name="isRunning"/> is <see langword="false"/>, and <paramref name="lineCount"/> is zero.
    /// </summary>
    /// <param name="isExpanded">Whether the drawer is expanded.</param>
    /// <param name="isRunning">Whether a task is actively running.</param>
    /// <param name="lineCount">Buffered log line count.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenDrawerIdleEmpty(bool isExpanded, bool isRunning, int lineCount)
        => isExpanded && !isRunning && lineCount == 0 ? Visibility.Visible : Visibility.Collapsed;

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
            : TryGetLocalizationService()?.FormatOrFallback(
                "AppsExplore_PostInstallPrompt",
                $"Installed '{packageName}'. Bind a Win+R alias for instant launching?",
                packageName) ?? $"Installed '{packageName}'. Bind a Win+R alias for instant launching?";

    /// <summary>
    /// Formats a localized Explore catalog result count label.
    /// </summary>
    /// <param name="count">Matched catalog entry count.</param>
    /// <returns>Localized count summary.</returns>
    public static string FormatCatalogResultsCount(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsExplore_ResultsCount", $"{count} packages", count)
           ?? $"{count} packages";

    /// <summary>
    /// Formats a localized Scoop cache file count label.
    /// </summary>
    /// <param name="count">Number of files in Scoop cache directories.</param>
    /// <returns>Localized file count text.</returns>
    public static string FormatCacheFilesCount(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsMaintenance_CacheFilesFormat", $"{count} cached file(s)", count)
           ?? $"{count} cached file(s)";

    /// <summary>
    /// Formats a localized Scoop old versions summary label.
    /// </summary>
    /// <param name="dirCount">Old version directory count.</param>
    /// <param name="appCount">Affected app count.</param>
    /// <returns>Localized old versions summary text.</returns>
    public static string FormatOldVersionsSummary(int dirCount, int appCount)
        => TryGetLocalizationService()?.FormatOrFallback(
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
        var label = TryGetLocalizationService()?.GetStringOrFallback(resourceKey, fallbackLabel) ?? fallbackLabel;
        return $"{label} ({count})";
    }

    /// <summary>
    /// Formats a localized origin pill label for an effective <c>PATH</c> entry.
    /// </summary>
    /// <param name="origin">Classified domain origin.</param>
    /// <returns>Localized origin badge text.</returns>
    public static string FormatPathOrigin(PathEntryOrigin origin)
    {
        var loc = TryGetLocalizationService();
        return origin switch
        {
            PathEntryOrigin.WinRackRun => loc?.GetStringOrFallback("Sdks_PathOrigin_WinRackRun", "WinRack Run") ?? "WinRack Run",
            PathEntryOrigin.ScoopShims => loc?.GetStringOrFallback("Sdks_PathOrigin_ScoopShims", "Scoop Shims") ?? "Scoop Shims",
            PathEntryOrigin.VfoxManaged => loc?.GetStringOrFallback("Sdks_PathOrigin_VfoxManaged", "vfox") ?? "vfox",
            _ => loc?.GetStringOrFallback("Sdks_PathOrigin_SystemOrUser", "System / User") ?? "System / User",
        };
    }

    /// <summary>
    /// Formats the contextual action button text for a detected <c>PATH</c> shadow conflict.
    /// </summary>
    /// <param name="involvesWinRackRun">Whether the conflict involves WinRack Run shortcuts.</param>
    /// <param name="involvesScoop">Whether the conflict involves Scoop shims.</param>
    /// <param name="involvesVfox">Whether the conflict involves <c>vfox</c>.</param>
    /// <returns>Localized action label matching <c>SdksOverviewViewModel.OpenConflictTargetCommand</c>.</returns>
    public static string FormatConflictActionLabel(bool involvesWinRackRun, bool involvesScoop, bool involvesVfox)
    {
        var loc = TryGetLocalizationService();
        if (involvesWinRackRun)
        {
            return loc?.GetStringOrFallback("Sdks_Conflict_ActionRun", "Inspect in Run") ?? "Inspect in Run";
        }

        if (involvesScoop && !involvesVfox)
        {
            return loc?.GetStringOrFallback("Sdks_Conflict_ActionApps", "Inspect in Apps") ?? "Inspect in Apps";
        }

        return loc?.GetStringOrFallback("Sdks_Conflict_ActionPathSettings", "PATH Settings") ?? "PATH Settings";
    }

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when a diagnostic scan has completed with zero findings.
    /// </summary>
    /// <param name="hasReport">Whether a report was loaded.</param>
    /// <param name="issueCount">Number of findings returned.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenHealthyReport(bool hasReport, int issueCount)
        => hasReport && issueCount == 0 ? Visibility.Visible : Visibility.Collapsed;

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
    {
        var loc = TryGetLocalizationService();
        return kind switch
        {
            SnapshotTargetKind.JsonFile => "JSON",
            SnapshotTargetKind.YamlFile => "YAML",
            SnapshotTargetKind.RegistryValue => loc?.GetStringOrFallback("Settings_SnapshotKind_Registry", "Registry") ?? "Registry",
            SnapshotTargetKind.TextFile => loc?.GetStringOrFallback("Settings_SnapshotKind_Text", "Text") ?? "Text",
            _ => kind.ToString(),
        };
    }

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="level"/> equals <see cref="HeadlessRiskLevel.L0ReadOnly"/>.
    /// </summary>
    /// <param name="level">Headless security tier.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenTierL0(HeadlessRiskLevel level)
        => level == HeadlessRiskLevel.L0ReadOnly ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="level"/> equals <see cref="HeadlessRiskLevel.L1SafeLaunch"/>.
    /// </summary>
    /// <param name="level">Headless security tier.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenTierL1(HeadlessRiskLevel level)
        => level == HeadlessRiskLevel.L1SafeLaunch ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="level"/> equals <see cref="HeadlessRiskLevel.L2GuardedWrite"/>.
    /// </summary>
    /// <param name="level">Headless security tier.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenTierL2(HeadlessRiskLevel level)
        => level == HeadlessRiskLevel.L2GuardedWrite ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="level"/> equals <see cref="HeadlessRiskLevel.L3InteractiveOnly"/>.
    /// </summary>
    /// <param name="level">Headless security tier.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenTierL3(HeadlessRiskLevel level)
        => level == HeadlessRiskLevel.L3InteractiveOnly ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an installed Scoop package is healthy, unheld, and up to date.
    /// </summary>
    /// <param name="hasUpdate">Whether a newer local catalog version exists.</param>
    /// <param name="isHeld">Whether the package is pinned via <c>scoop hold</c>.</param>
    /// <param name="isBroken">Whether the package metadata is broken.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenUpToDate(bool hasUpdate, bool isHeld, bool isBroken)
        => !hasUpdate && !isHeld && !isBroken ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Formats a localized single-app update CTA label targeting <paramref name="latestVersion"/>.
    /// </summary>
    /// <param name="latestVersion">Latest available local catalog version.</param>
    /// <returns>Localized label such as <c>Update to 26.07</c>.</returns>
    public static string FormatUpdateToVersion(string? latestVersion)
    {
        var loc = TryGetLocalizationService();
        if (string.IsNullOrWhiteSpace(latestVersion))
        {
            return loc?.GetStringOrFallback("AppsInstalledDetailUpdateButton.Content", "Update") ?? "Update";
        }

        return loc?.FormatOrFallback("AppsInstalled_UpdateToFormat", $"Update to {latestVersion}", latestVersion)
               ?? $"Update to {latestVersion}";
    }

    /// <summary>
    /// Formats a localized bulk-update CTA label displaying the pending update count.
    /// </summary>
    /// <param name="count">Number of updatable Scoop packages.</param>
    /// <returns>Localized label such as <c>Update All (3)</c>.</returns>
    public static string FormatUpdateAllLabel(int count)
        => TryGetLocalizationService()?.FormatOrFallback("AppsInstalled_UpdateAllFormat", $"Update All ({count})", count)
           ?? $"Update All ({count})";

    /// <summary>
    /// Formats a localized batch-install label for missing optional terminal kit components.
    /// </summary>
    /// <param name="missingCount">Number of missing kit components.</param>
    /// <returns>Localized CTA label such as <c>Install All (3)</c>.</returns>
    public static string FormatMissingKitLabel(int missingCount)
        => TryGetLocalizationService()?.FormatOrFallback("Terminal_Kit_InstallMissingFormat", $"Install All ({missingCount})", missingCount)
           ?? $"Install All ({missingCount})";

    /// <summary>
    /// Formats a localized synchronization badge label for a proxy engine target.
    /// </summary>
    /// <param name="isSynced">Whether the engine matches WinRack's unified proxy preference.</param>
    /// <returns>Localized <c>Synced</c> or <c>Pending sync</c> badge text.</returns>
    public static string FormatProxySyncBadge(bool isSynced)
    {
        var loc = TryGetLocalizationService();
        return isSynced
            ? loc?.GetStringOrFallback("Settings_Proxy_SyncedBadge", "Synced with WinRack") ?? "Synced with WinRack"
            : loc?.GetStringOrFallback("Settings_Proxy_PendingSyncBadge", "Pending sync") ?? "Pending sync";
    }

    /// <summary>
    /// Formats a localized status badge for Windows Terminal detection in onboarding.
    /// </summary>
    /// <param name="installed">Whether Windows Terminal was detected.</param>
    /// <returns>Localized installed or missing badge label.</returns>
    public static string FormatOnboardingWtBadge(bool installed)
    {
        var loc = TryGetLocalizationService();
        return installed
            ? loc?.GetStringOrFallback("Onboarding_Step1_WtInstalledBadge", "Installed") ?? "Installed"
            : loc?.GetStringOrFallback("Onboarding_Step1_WtMissingBadge", "Not installed") ?? "Not installed";
    }

    /// <summary>
    /// Formats a localized status badge for PowerShell 7 detection in onboarding.
    /// </summary>
    /// <param name="installed">Whether PowerShell 7 was detected.</param>
    /// <param name="version">Detected PowerShell 7 version text, if available.</param>
    /// <returns>Localized installed-version or legacy-5.1 badge label.</returns>
    public static string FormatOnboardingPwshBadge(bool installed, string? version)
    {
        var loc = TryGetLocalizationService();
        if (!installed)
        {
            return loc?.GetStringOrFallback("Onboarding_Step1_PwshMissingBadge", "Windows PowerShell 5.1 only")
                   ?? "Windows PowerShell 5.1 only";
        }

        return string.IsNullOrWhiteSpace(version)
            ? loc?.GetStringOrFallback("Onboarding_Step1_PwshInstalledBadge", "Installed") ?? "Installed"
            : loc?.FormatOrFallback("Onboarding_Step1_PwshVersionFormat", $"Installed v{version}", version)
              ?? $"Installed v{version}";
    }

    /// <summary>
    /// Formats a localized badge count showing selected optional terminal kit components (<c>X / 5</c>).
    /// </summary>
    /// <param name="selectedCount">Number of selected kit items.</param>
    /// <returns>Localized count summary.</returns>
    public static string FormatOnboardingKitSelectedCount(int selectedCount)
        => TryGetLocalizationService()?.FormatOrFallback(
            "Onboarding_Step4_KitSelectedCountFormat",
            $"{selectedCount} / 5 selected",
            selectedCount) ?? $"{selectedCount} / 5 selected";

    /// <summary>
    /// Formats the toggle-all button label for the 5-item optional terminal kit in onboarding.
    /// </summary>
    /// <param name="allSelected">Whether all 5 kit items are currently selected.</param>
    /// <returns>Localized select-all or deselect-all label.</returns>
    public static string FormatOnboardingToggleAllKitLabel(bool allSelected)
    {
        var loc = TryGetLocalizationService();
        return allSelected
            ? loc?.GetStringOrFallback("Onboarding_Step4_KitClearAll", "Deselect all") ?? "Deselect all"
            : loc?.GetStringOrFallback("Onboarding_Step4_KitSelectAll", "Select all 5") ?? "Select all 5";
    }

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an installed app has an update available and is not routed
    /// through the dedicated WinRack detached self-update action button.
    /// </summary>
    /// <param name="hasUpdate">Whether a newer catalog version is available.</param>
    /// <param name="isSelfUpdateEligible">Whether the dedicated P2 WinRack self-update button is shown instead.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenRegularAppUpdate(bool hasUpdate, bool isSelfUpdateEligible)
        => hasUpdate && !isSelfUpdateEligible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when the post-update relaunch checkbox should be displayed for an
    /// occupied application row inside <c>RunningAppsUpdateDialog</c>.
    /// </summary>
    /// <param name="canAutoClose">Whether WinRack is permitted to close the process.</param>
    /// <param name="stage">Current coordination lifecycle stage.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenOccupiedCanConfigureRelaunch(bool canAutoClose, OccupiedAppUpdateStage stage)
        => canAutoClose && stage is OccupiedAppUpdateStage.Pending or OccupiedAppUpdateStage.AwaitingForceKillConfirmation or OccupiedAppUpdateStage.Failed
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an onboarding step is currently active and not yet completed.
    /// </summary>
    /// <param name="isActive">Whether the step is currently selected.</param>
    /// <param name="isDone">Whether the step is completed.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenStepActiveNotDone(bool isActive, bool isDone)
        => isActive && !isDone ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an onboarding step is neither active nor completed.
    /// </summary>
    /// <param name="isActive">Whether the step is currently selected.</param>
    /// <param name="isDone">Whether the step is completed.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenStepPending(bool isActive, bool isDone)
        => !isActive && !isDone ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Formats a localized status badge label for an <see cref="OccupiedAppUpdateStage"/> row state.
    /// </summary>
    /// <param name="stage">Current occupied-app update stage.</param>
    /// <returns>Localized badge text.</returns>
    public static string FormatOccupiedUpdateStage(OccupiedAppUpdateStage stage)
    {
        var loc = TryGetLocalizationService();
        return stage switch
        {
            OccupiedAppUpdateStage.Pending => loc?.GetStringOrFallback("Dialog_RunningUpdate_StagePending", "Running") ?? "Running",
            OccupiedAppUpdateStage.Working => loc?.GetStringOrFallback("Dialog_RunningUpdate_StageWorking", "Updating") ?? "Updating",
            OccupiedAppUpdateStage.AwaitingForceKillConfirmation => loc?.GetStringOrFallback("Dialog_RunningUpdate_StageAwaitingConfirm", "Needs confirmation") ?? "Needs confirmation",
            OccupiedAppUpdateStage.Succeeded => loc?.GetStringOrFallback("Dialog_RunningUpdate_StageSucceeded", "Updated") ?? "Updated",
            OccupiedAppUpdateStage.Skipped => loc?.GetStringOrFallback("Dialog_RunningUpdate_StageSkipped", "Skipped") ?? "Skipped",
            OccupiedAppUpdateStage.Failed => loc?.GetStringOrFallback("Dialog_RunningUpdate_StageFailed", "Failed") ?? "Failed",
            _ => stage.ToString(),
        };
    }

    private static readonly char[] SdkTreePrefixChars = [' ', '\t', '|', '│', '├', '└', '─', '┬', '•', '*', '>', '-'];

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
    /// Returns <see cref="Visibility.Visible"/> when <see cref="FormatSdkVersionSubtitle"/> produces non-empty metadata.
    /// </summary>
    /// <param name="rawLabel">Raw trimmed CLI label captured from <c>vfox ls</c>.</param>
    /// <param name="version">Normalized SDK version already displayed as the primary row title.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenSdkVersionSubtitleNonEmpty(string? rawLabel, string? version)
        => string.IsNullOrWhiteSpace(FormatSdkVersionSubtitle(rawLabel, version))
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>
    /// Returns <c>1.0</c> when <paramref name="value"/> is <see langword="true"/> and <c>0.0</c> otherwise,
    /// allowing indeterminate progress bars to occupy a constant height without causing layout shifts.
    /// </summary>
    /// <param name="value">Loading or busy flag.</param>
    /// <returns><c>1.0</c> when active; <c>0.0</c> when idle.</returns>
    public static double OpacityWhenTrue(bool value)
        => value ? 1.0 : 0.0;

    /// <summary>
    /// Returns <c>1.0</c> when either <paramref name="first"/> or <paramref name="second"/> is <see langword="true"/>;
    /// otherwise <c>0.0</c>.
    /// </summary>
    /// <param name="first">First active state flag.</param>
    /// <param name="second">Second active state flag.</param>
    /// <returns><c>1.0</c> when either flag is true; <c>0.0</c> otherwise.</returns>
    public static double OpacityWhenAnyTrue(bool first, bool second)
        => first || second ? 1.0 : 0.0;

    /// <summary>
    /// Returns <see langword="true"/> when either <paramref name="first"/> or <paramref name="second"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="first">First boolean value.</param>
    /// <param name="second">Second boolean value.</param>
    /// <returns>Logical OR result.</returns>
    public static bool AnyTrue(bool first, bool second)
        => first || second;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when a Checkup rule is currently passing.
    /// </summary>
    /// <param name="severity">Evaluated Checkup severity.</param>
    /// <returns><see cref="Visibility.Visible"/> when <see cref="CheckupSeverity.Pass"/>; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenCheckupPass(CheckupSeverity severity)
        => severity == CheckupSeverity.Pass ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Collapsed"/> when a Checkup rule is passing; otherwise <see cref="Visibility.Visible"/>.
    /// </summary>
    /// <param name="severity">Evaluated Checkup severity.</param>
    /// <returns>Visibility hiding dismiss/restore controls for passing rules.</returns>
    public static Visibility CollapsedWhenCheckupPass(CheckupSeverity severity)
        => severity == CheckupSeverity.Pass ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> only when an automatic fix is currently actionable for a Checkup rule.
    /// </summary>
    /// <param name="canAutoFix">Whether auto-fix is supported for the rule.</param>
    /// <param name="isDismissed">Whether the rule is currently dismissed.</param>
    /// <param name="severity">Current rule evaluation severity.</param>
    /// <returns><see cref="Visibility.Visible"/> when actionable; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenCanAutoFixRule(bool canAutoFix, bool isDismissed, CheckupSeverity severity)
        => CanAutoFixRule(canAutoFix, isDismissed, severity) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Formats the localized action button label for dismissing or restoring a baseline Checkup rule.
    /// </summary>
    /// <param name="isDismissed">Whether the rule is currently dismissed.</param>
    /// <returns>Localized <c>Restore</c> when dismissed, or <c>Ignore</c> when active.</returns>
    public static string FormatCheckupDismissLabel(bool isDismissed)
    {
        var localization = TryGetLocalizationService();
        return isDismissed
            ? localization?.GetStringOrFallback("AppsMaintenance_Rule_Restore", "Restore") ?? "Restore"
            : localization?.GetStringOrFallback("AppsMaintenance_Rule_Ignore", "Ignore") ?? "Ignore";
    }

    /// <summary>
    /// Formats a localized badge showing how many installed SDKs have an active global version.
    /// </summary>
    /// <param name="activeCount">Number of globally active SDKs.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatActiveGlobalSdksBadge(int activeCount)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_GlobalSdks", $"{activeCount} active global", activeCount)
           ?? $"{activeCount} active global";

    /// <summary>
    /// Formats a localized badge showing active PATH shadow conflicts.
    /// </summary>
    /// <param name="count">Active non-ignored PATH conflict count.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatPathConflictsBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_PathConflicts", $"{count} PATH shadow(s)", count)
           ?? $"{count} PATH shadow(s)";

    /// <summary>
    /// Formats a localized badge showing pending Checkup baseline reminders.
    /// </summary>
    /// <param name="count">Pending Checkup warning/error count.</param>
    /// <returns>Localized badge label.</returns>
    public static string FormatBaselinesBadge(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_Badge_Baselines", $"{count} baseline alert(s)", count)
           ?? $"{count} baseline alert(s)";

    /// <summary>
    /// Formats a localized section heading with the updatable Scoop app count.
    /// </summary>
    /// <param name="count">Regular updatable Scoop app count.</param>
    /// <returns>Localized heading string.</returns>
    public static string FormatUpdatableSectionHeading(int count)
        => TryGetLocalizationService()?.FormatOrFallback("Overview_UpdatableApps_HeadingFormat", $"Updatable Scoop Apps ({count})", count)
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
    /// Resolves the packaged SVG icon URI for a <c>vfox</c> SDK plugin identifier.
    /// </summary>
    /// <param name="sdkName">Canonical <c>vfox</c> SDK name.</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG asset URI.</returns>
    public static string SdkIconUri(string? sdkName)
        => IconAssetCatalog.ResolveSdkIconUri(sdkName);

    /// <summary>
    /// Resolves the packaged SVG icon URI for an optional terminal productivity kit package.
    /// </summary>
    /// <param name="packageName">Canonical Scoop package name.</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG URI, or <see langword="null"/> if none is registered.</returns>
    public static string? TerminalKitIconUri(string? packageName)
        => IconAssetCatalog.ResolveTerminalKitIconUri(packageName);

    /// <summary>
    /// Resolves the optional brand SVG icon URI for a Scoop bucket card (<c>java</c>, <c>php</c>, <c>nerd-fonts</c>).
    /// </summary>
    /// <param name="bucketName">Scoop bucket name.</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG URI, or <see langword="null"/> when a Fluent glyph should be shown.</returns>
    public static string? BucketIconUri(string? bucketName)
        => IconAssetCatalog.TryResolveBucketSvgUri(bucketName);

    /// <summary>
    /// Resolves a Segoe Fluent Icons fallback glyph for a Scoop bucket card.
    /// </summary>
    /// <param name="bucketName">Scoop bucket name.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string BucketFallbackGlyph(string? bucketName)
        => IconAssetCatalog.ResolveBucketFallbackGlyph(bucketName);

    /// <summary>
    /// Resolves the best local executable path for extracting a native Shell icon for an installed Scoop package.
    /// </summary>
    /// <param name="primaryExecutable">Resolved primary executable metadata.</param>
    /// <param name="currentDirectory">Active Scoop <c>current</c> directory path, if present.</param>
    /// <param name="isBroken">Whether the installed Scoop app metadata is broken.</param>
    /// <returns>Local executable path when available; otherwise <see langword="null"/>.</returns>
    public static string? ResolveScoopAppIconPath(
        ScoopPrimaryExecutableResolution? primaryExecutable,
        string? currentDirectory,
        bool isBroken)
    {
        if (isBroken || primaryExecutable is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(primaryExecutable.PrimaryExecutablePath))
        {
            return primaryExecutable.PrimaryExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(currentDirectory) &&
            primaryExecutable.CandidateRelativePaths.Count > 0)
        {
            var firstCandidate = primaryExecutable.CandidateRelativePaths[0];
            if (!string.IsNullOrWhiteSpace(firstCandidate) && !Path.IsPathRooted(firstCandidate))
            {
                try
                {
                    var normalizedRoot = Path.GetFullPath(currentDirectory)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    var combinedPath = Path.GetFullPath(Path.Combine(currentDirectory, firstCandidate));
                    if (combinedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        return combinedPath;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a Segoe Fluent Icons fallback glyph for an installed Scoop application row.
    /// </summary>
    /// <param name="primaryExecutable">Resolved primary executable metadata.</param>
    /// <param name="isBroken">Whether the installed Scoop app metadata is broken.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string ResolveScoopAppFallbackGlyph(
        ScoopPrimaryExecutableResolution? primaryExecutable,
        bool isBroken)
    {
        if (isBroken)
        {
            return "\uE7BA";
        }

        return !string.IsNullOrWhiteSpace(primaryExecutable?.PrimaryExecutablePath)
            ? "\uE71D"
            : "\uE756";
    }

    /// <summary>
    /// Resolves the best local file or directory path for extracting a native Shell icon for a Run shortcut item.
    /// </summary>
    /// <param name="kind">Shortcut target classification.</param>
    /// <param name="iconPath">Optional custom icon path override.</param>
    /// <param name="targetPath">Configured shortcut target path or URL.</param>
    /// <param name="shortcutFilePath">Managed <c>.lnk</c> or <c>.url</c> file path.</param>
    /// <returns>Local icon source path, or <see langword="null"/> for URL shortcuts without a local custom icon.</returns>
    public static string? ResolveShortcutIconPath(
        ShortcutTargetKind kind,
        string? iconPath,
        string? targetPath,
        string? shortcutFilePath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            return iconPath;
        }

        if (kind == ShortcutTargetKind.Url)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            return targetPath;
        }

        return shortcutFilePath;
    }

    /// <summary>
    /// Resolves a Segoe Fluent Icons fallback glyph for a Run shortcut item based on its target kind.
    /// </summary>
    /// <param name="kind">Shortcut target kind.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string ShortcutKindFallbackGlyph(ShortcutTargetKind kind) => kind switch
    {
        ShortcutTargetKind.Directory => "\uE8B7",
        ShortcutTargetKind.Url => "\uE774",
        _ => "\uE768",
    };
}
