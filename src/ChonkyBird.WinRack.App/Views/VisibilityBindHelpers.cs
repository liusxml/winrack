using ChonkyBird.WinRack.App.Views.Controls;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using Microsoft.UI.Xaml;

namespace ChonkyBird.WinRack.App.Views;

/// <summary>
/// Pure, compile-time safe static visibility, boolean, opacity, and semantic status-pill tone helpers
/// consumed by WinUI 3 <c>{x:Bind}</c> expressions with zero DI or localization dependencies.
/// </summary>
public static class VisibilityBindHelpers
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
    /// Returns <see cref="Visibility.Visible"/> when loading has finished and the item count is zero;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="isLoading">Whether an asynchronous load is in progress.</param>
    /// <param name="count">Current visible item count.</param>
    /// <returns><see cref="Visibility.Visible"/> only when idle and empty.</returns>
    public static Visibility VisibleWhenNotLoadingAndZero(bool isLoading, int count)
        => !isLoading && count == 0 ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see cref="Visibility.Collapsed"/> when <paramref name="text"/> is non-empty;
    /// otherwise <see cref="Visibility.Visible"/>.
    /// </summary>
    /// <param name="text">Text to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility CollapsedWhenNonEmpty(string? text)
        => string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="value"/> is not <see langword="null"/>;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="value">Object reference to inspect.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenNotNull(object? value)
        => value is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when an arbitrary bound object is <see langword="null"/>.
    /// </summary>
    /// <param name="value">Nullable bound reference.</param>
    /// <returns><see cref="Visibility.Visible"/> when null; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenNull(object? value)
        => value is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="count"/> is greater than zero;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="count">Collection or item count.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenPositive(int count)
        => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="count"/> equals zero;
    /// otherwise <see cref="Visibility.Collapsed"/>.
    /// </summary>
    /// <param name="count">Collection item count.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenZero(int count)
        => count == 0 ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see langword="true"/> when either <paramref name="first"/> or <paramref name="second"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="first">First boolean value.</param>
    /// <param name="second">Second boolean value.</param>
    /// <returns>Logical OR result.</returns>
    public static bool AnyTrue(bool first, bool second)
        => first || second;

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
    /// Determines whether the manual update check result permits opening a newer release link.
    /// </summary>
    /// <param name="result">Latest update check result.</param>
    /// <returns><see cref="Visibility.Visible"/> when an update is available; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenUpdateAvailable(UpdateCheckResult? result)
        => result?.IsUpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see cref="Visibility.Visible"/> when a diagnostic scan has completed with zero findings.
    /// </summary>
    /// <param name="hasReport">Whether a report was loaded.</param>
    /// <param name="issueCount">Number of findings returned.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenHealthyReport(bool hasReport, int issueCount)
        => hasReport && issueCount == 0 ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see cref="Visibility.Visible"/> when <paramref name="condition"/> is <see langword="false"/>
    /// and <paramref name="text"/> is neither empty nor whitespace.
    /// </summary>
    /// <param name="condition">Boolean flag that must be <see langword="false"/>.</param>
    /// <param name="text">Text that must be non-empty.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenFalseAndNonEmpty(bool condition, string? text)
        => !condition && !string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see cref="Visibility.Visible"/> when an installed Scoop package is healthy, unheld, and up to date.
    /// </summary>
    /// <param name="hasUpdate">Whether a newer local catalog version exists.</param>
    /// <param name="isHeld">Whether the package is pinned via <c>scoop hold</c>.</param>
    /// <param name="isBroken">Whether the package metadata is broken.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenUpToDate(bool hasUpdate, bool isHeld, bool isBroken)
        => !hasUpdate && !isHeld && !isBroken ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns <see cref="Visibility.Visible"/> when <see cref="ViewBindHelpers.FormatSdkVersionSubtitle"/> produces non-empty metadata.
    /// </summary>
    /// <param name="rawLabel">Raw trimmed CLI label captured from <c>vfox ls</c>.</param>
    /// <param name="version">Normalized SDK version already displayed as the primary row title.</param>
    /// <returns>Corresponding XAML visibility value.</returns>
    public static Visibility VisibleWhenSdkVersionSubtitleNonEmpty(string? rawLabel, string? version)
        => string.IsNullOrWhiteSpace(ViewBindHelpers.FormatSdkVersionSubtitle(rawLabel, version))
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
        => canAutoFix && !isDismissed && severity != CheckupSeverity.Pass && severity != CheckupSeverity.PolicyLocked
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// Returns <see cref="Visibility.Visible"/> when a <c>vfox doctor</c> finding is active (not already muted)
    /// and carries a non-empty finding code eligible for one-shot <c>--ignore</c> muting.
    /// </summary>
    /// <param name="ignored">Whether the finding is already muted.</param>
    /// <param name="code">Finding identifier code.</param>
    /// <returns><see cref="Visibility.Visible"/> when the finding can be muted for this run; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility VisibleWhenDoctorMuteable(bool ignored, string? code)
        => !ignored && !string.IsNullOrWhiteSpace(code)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// Maps an infrastructure readiness pair onto a <see cref="StatusPillTone"/>.
    /// </summary>
    /// <param name="isReady">Whether the tool is installed and ready.</param>
    /// <param name="isMissing">Whether the tool is confirmed missing.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone InfraPillTone(bool isReady, bool isMissing)
    {
        if (isReady)
        {
            return StatusPillTone.Success;
        }

        return isMissing ? StatusPillTone.Warning : StatusPillTone.Neutral;
    }

    /// <summary>
    /// Maps a boolean ready flag onto <see cref="StatusPillTone.Success"/> or <see cref="StatusPillTone.Neutral"/>.
    /// </summary>
    /// <param name="isReady">Readiness flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone ReadyOrNeutralTone(bool isReady)
        => isReady ? StatusPillTone.Success : StatusPillTone.Neutral;

    /// <summary>
    /// Maps a boolean aligned/healthy flag onto <see cref="StatusPillTone.Success"/> or <see cref="StatusPillTone.Warning"/>.
    /// </summary>
    /// <param name="isSuccess">Healthy or aligned flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone SuccessOrWarningTone(bool isSuccess)
        => isSuccess ? StatusPillTone.Success : StatusPillTone.Warning;

    /// <summary>
    /// Maps a boolean healthy flag onto <see cref="StatusPillTone.Success"/> or <see cref="StatusPillTone.Danger"/>.
    /// </summary>
    /// <param name="isHealthy">Healthy flag.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone SuccessOrDangerTone(bool isHealthy)
        => isHealthy ? StatusPillTone.Success : StatusPillTone.Danger;

    /// <summary>
    /// Maps a nullable <see cref="RunShortcutItem"/> onto its semantic health pill tone without relying on XAML enum fallback conversion.
    /// </summary>
    /// <param name="shortcut">Selected shortcut, or <see langword="null"/> when none is selected.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone ShortcutHealthTone(RunShortcutItem? shortcut)
        => shortcut is null
            ? StatusPillTone.Neutral
            : SuccessOrDangerTone(shortcut.IsHealthy);

    /// <summary>
    /// Maps a WinRackMcp CLI security tier onto a <see cref="StatusPillTone"/>.
    /// </summary>
    /// <param name="level">Security tier level.</param>
    /// <returns>Semantic status pill tone.</returns>
    public static StatusPillTone TierTone(HeadlessRiskLevel level) => level switch
    {
        HeadlessRiskLevel.L0ReadOnly => StatusPillTone.Success,
        HeadlessRiskLevel.L1SafeLaunch => StatusPillTone.Accent,
        HeadlessRiskLevel.L2GuardedWrite => StatusPillTone.Warning,
        _ => StatusPillTone.Danger,
    };
}
