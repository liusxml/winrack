using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup;

/// <summary>
/// Categorizes a Checkup diagnostic rule into user optimization baselines or required system health checks.
/// </summary>
public enum CheckupRuleCategory
{
    /// <summary>
    /// Recommended optimization baseline rule (auto-selected during new setup; dismissible by existing users).
    /// </summary>
    Baseline = 0,

    /// <summary>
    /// Prerequisite system health check (NTFS filesystem, free disk space, PowerShell, core tools).
    /// </summary>
    SystemHealth = 1,
}

/// <summary>
/// Severity outcome produced by evaluating a Checkup rule.
/// </summary>
public enum CheckupSeverity
{
    /// <summary>
    /// Condition satisfied cleanly.
    /// </summary>
    Pass = 0,

    /// <summary>
    /// Informational finding or optional improvement hint.
    /// </summary>
    Info = 1,

    /// <summary>
    /// Non-blocking recommendation or missing optional optimization.
    /// </summary>
    Warning = 2,

    /// <summary>
    /// Critical environment issue requiring user attention.
    /// </summary>
    Error = 3,

    /// <summary>
    /// Setting is locked by Windows Group Policy (GPO) and cannot be modified by WinRack.
    /// </summary>
    PolicyLocked = 4,

    /// <summary>
    /// Rule was explicitly dismissed by the user in <c>settings.json</c>.
    /// </summary>
    Dismissed = 5,
}

/// <summary>
/// Immutable evaluation snapshot passed to each <see cref="ICheckupRule"/> during a checkup run.
/// </summary>
/// <param name="Roots">Resolved Scoop installation roots.</param>
/// <param name="Settings">Effective WinRack settings including dismissed rule IDs.</param>
/// <param name="ScoopConfig">Parsed Scoop <c>config.json</c> snapshot.</param>
/// <param name="InstalledApps">Installed Scoop applications across User and Global scopes.</param>
/// <param name="Buckets">Configured local Scoop buckets.</param>
/// <param name="WinRackDataDirectory">WinRack managed data root directory.</param>
/// <param name="ScoopConfigLoadFailure">Structured error when Scoop <c>config.json</c> exists but could not be parsed.</param>
/// <param name="AdditionalEnvironmentVariables">Optional transient environment variables (such as onboarding proxy settings) passed to child commands without persistence.</param>
public sealed record CheckupContext(
    ScoopRootResolution? Roots,
    WinRackSettings Settings,
    ScoopConfigSnapshot? ScoopConfig,
    IReadOnlyList<ScoopInstalledApp> InstalledApps,
    IReadOnlyList<ScoopBucketInfo> Buckets,
    string WinRackDataDirectory,
    WinRackFailure? ScoopConfigLoadFailure = null,
    IReadOnlyDictionary<string, string?>? AdditionalEnvironmentVariables = null);

/// <summary>
/// Individual rule evaluation result produced by <see cref="ICheckupRule"/>.
/// </summary>
/// <param name="RuleId">Stable rule identifier.</param>
/// <param name="Category">Rule classification (<c>Baseline</c> or <c>SystemHealth</c>).</param>
/// <param name="Title">Short English diagnostic title (localized at Presentation/UI layer via <c>RuleId</c>).</param>
/// <param name="Summary">Redacted diagnostic status explanation.</param>
/// <param name="Severity">Evaluated severity status.</param>
/// <param name="RequiresElevation">Whether fixing this rule triggers the restricted UAC helper.</param>
/// <param name="CanAutoFix">Whether WinRack can remediate this rule automatically right now.</param>
/// <param name="IsDismissed">Whether this rule is currently suppressed via <c>dismissedCheckupRuleIds</c>.</param>
/// <param name="RemediationHint">Optional manual guidance or command hint.</param>
public sealed record CheckupItemResult(
    string RuleId,
    CheckupRuleCategory Category,
    string Title,
    string Summary,
    CheckupSeverity Severity,
    bool RequiresElevation,
    bool CanAutoFix,
    bool IsDismissed = false,
    string? RemediationHint = null);

/// <summary>
/// Aggregated report produced by <see cref="ICheckupEngine.RunAsync"/>.
/// </summary>
/// <param name="CheckedAtUtc">UTC timestamp when checkup evaluation finished.</param>
/// <param name="Context">Immutable context snapshot evaluated.</param>
/// <param name="Items">Individual rule evaluation results.</param>
/// <param name="ExternalCheckupNotices">Optional notices parsed from native <c>scoop checkup</c> output.</param>
/// <param name="PassCount">Count of passing rules.</param>
/// <param name="WarningCount">Count of active warning/info/policy-locked rules.</param>
/// <param name="ErrorCount">Count of active error rules.</param>
/// <param name="DismissedCount">Count of dismissed baseline rules.</param>
public sealed record CheckupReport(
    DateTimeOffset CheckedAtUtc,
    CheckupContext Context,
    IReadOnlyList<CheckupItemResult> Items,
    IReadOnlyList<CheckupOutputNotice> ExternalCheckupNotices,
    int PassCount,
    int WarningCount,
    int ErrorCount,
    int DismissedCount);

/// <summary>
/// Structured external notice extracted from <c>scoop checkup</c> CLI output.
/// </summary>
/// <param name="CategoryKey">Normalized category keyword (for example <c>long_paths</c> or <c>defender</c>).</param>
/// <param name="Severity">Classified severity.</param>
/// <param name="Message">ANSI-stripped, secret-redacted output line.</param>
public sealed record CheckupOutputNotice(
    string CategoryKey,
    CheckupSeverity Severity,
    string Message);
