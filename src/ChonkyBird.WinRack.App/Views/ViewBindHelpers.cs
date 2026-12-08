using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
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
    /// Determines whether the task drawer bar should be displayed for the given state and expansion flag.
    /// </summary>
    /// <param name="state">Active task execution state.</param>
    /// <param name="isExpanded">Whether the drawer log panel is expanded.</param>
    /// <returns><see cref="Visibility.Visible"/> when expanded or non-idle; otherwise <see cref="Visibility.Collapsed"/>.</returns>
    public static Visibility IsDrawerVisible(TaskExecutionState state, bool isExpanded)
        => isExpanded || state != TaskExecutionState.Idle ? Visibility.Visible : Visibility.Collapsed;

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
    /// Returns a concise display tag for a Scoop installation scope.
    /// </summary>
    /// <param name="scope">Scoop package scope.</param>
    /// <returns><c>Global</c> or <c>User</c>.</returns>
    public static string FormatScopeTag(ScoopScope scope)
        => scope == ScoopScope.Global ? "Global" : "User";

    /// <summary>
    /// Formats snapshot creation timestamp, trigger domain, and entry count for display.
    /// </summary>
    /// <param name="snapshot">Change journal snapshot.</param>
    /// <returns>Concise single-line metadata summary.</returns>
    public static string FormatSnapshotMetadata(ChangeSnapshot? snapshot)
        => snapshot is null
            ? string.Empty
            : $"{snapshot.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {snapshot.Trigger} · {snapshot.Entries.Count}";

    /// <summary>
    /// Formats snapshot creation timestamp, trigger domain, and entry count for display.
    /// </summary>
    /// <param name="createdAtUtc">UTC creation timestamp.</param>
    /// <param name="trigger">Change trigger domain.</param>
    /// <param name="entryCount">Number of captured snapshot entries.</param>
    /// <returns>Concise single-line metadata summary.</returns>
    public static string FormatSnapshotSummary(DateTimeOffset createdAtUtc, ChangeTrigger trigger, int entryCount)
        => $"{createdAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {trigger} · {entryCount}";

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
}
