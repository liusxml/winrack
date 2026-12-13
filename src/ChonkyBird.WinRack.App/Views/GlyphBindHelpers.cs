using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.App.Views;

/// <summary>
/// Pure, compile-time safe static Segoe Fluent Icons glyph, brand SVG URI, and native shell icon path helpers
/// consumed by WinUI 3 <c>{x:Bind}</c> expressions with zero DI or localization dependencies.
/// </summary>
public static class GlyphBindHelpers
{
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
