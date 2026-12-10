using System.Globalization;
using ChonkyBird.WinRack.Core.Launcher.Models;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Run;

/// <summary>
/// Ownership filter options shown on the Run alias management page.
/// </summary>
public enum RunOwnerFilter
{
    /// <summary>
    /// Display all shortcuts regardless of ownership.
    /// </summary>
    All = 0,

    /// <summary>
    /// Display only user-created custom shortcuts.
    /// </summary>
    UserCustom = 1,

    /// <summary>
    /// Display only shortcuts managed by Scoop package integration.
    /// </summary>
    ScoopManaged = 2,

    /// <summary>
    /// Display only broken shortcuts whose target or link file needs repair.
    /// </summary>
    Broken = 3,
}

/// <summary>
/// Presentation row model wrapping a <see cref="ShortcutDiagnosticItem"/> with UI-friendly display metadata.
/// </summary>
public sealed class RunShortcutItem
{
    /// <summary>
    /// Initializes a new <see cref="RunShortcutItem"/>.
    /// </summary>
    /// <param name="diagnostic">Core health diagnostic item.</param>
    /// <param name="ownerDisplay">Localized ownership badge label.</param>
    /// <param name="kindDisplay">Localized target kind label.</param>
    /// <param name="healthDisplay">Localized health status label.</param>
    /// <param name="isHealthUnknown">
    /// <see langword="true"/> when catalog health inspection failed before checking entries.
    /// </param>
    public RunShortcutItem(
        ShortcutDiagnosticItem diagnostic,
        string ownerDisplay,
        string kindDisplay,
        string healthDisplay,
        bool isHealthUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerDisplay);
        ArgumentException.ThrowIfNullOrWhiteSpace(kindDisplay);
        ArgumentException.ThrowIfNullOrWhiteSpace(healthDisplay);

        Diagnostic = diagnostic;
        OwnerDisplay = ownerDisplay;
        KindDisplay = kindDisplay;
        HealthDisplay = healthDisplay;
        IsHealthUnknown = isHealthUnknown;
    }

    /// <summary>
    /// Gets the underlying Core shortcut diagnostic record.
    /// </summary>
    public ShortcutDiagnosticItem Diagnostic { get; }

    /// <summary>
    /// Gets the underlying catalog manifest entry.
    /// </summary>
    public ShortcutEntry Entry => Diagnostic.Entry;

    /// <summary>
    /// Gets the unique alias identifier.
    /// </summary>
    public string AliasId => Entry.AliasId;

    /// <summary>
    /// Gets the Win+R command alias.
    /// </summary>
    public string Alias => Entry.Alias;

    /// <summary>
    /// Gets the entry ownership classification.
    /// </summary>
    public ShortcutOwner Owner => Entry.Owner;

    /// <summary>
    /// Gets the shortcut target classification.
    /// </summary>
    public ShortcutTargetKind Kind => Entry.Kind;

    /// <summary>
    /// Gets the configured local target path or HTTP(S) URL.
    /// </summary>
    public string TargetPath => Entry.TargetPath;

    /// <summary>
    /// Gets optional executable arguments.
    /// </summary>
    public string? Arguments => Entry.Arguments;

    /// <summary>
    /// Gets optional working directory for executable shortcuts.
    /// </summary>
    public string? WorkingDirectory => Entry.WorkingDirectory;

    /// <summary>
    /// Gets optional custom icon path.
    /// </summary>
    public string? IconPath => Entry.IconPath;

    /// <summary>
    /// Gets the expected shortcut file path inside WinRack's <c>run/</c> directory.
    /// </summary>
    public string ShortcutFilePath => Diagnostic.ShortcutFilePath;

    /// <summary>
    /// Gets the inspected actual target recorded inside the on-disk shortcut file, if readable.
    /// </summary>
    public string? ActualFileTarget => Diagnostic.ActualFileTarget;

    /// <summary>
    /// Gets the diagnostic health status.
    /// </summary>
    public ShortcutHealthStatus HealthStatus => Diagnostic.Status;

    /// <summary>
    /// Gets optional human-readable health detail text.
    /// </summary>
    public string? HealthDetail => Diagnostic.Detail;

    /// <summary>
    /// Gets the localized ownership badge label.
    /// </summary>
    public string OwnerDisplay { get; }

    /// <summary>
    /// Gets the localized target kind label.
    /// </summary>
    public string KindDisplay { get; }

    /// <summary>
    /// Gets the localized health badge label.
    /// </summary>
    public string HealthDisplay { get; }

    /// <summary>
    /// Gets a value indicating whether health could not be verified because inspection failed.
    /// </summary>
    public bool IsHealthUnknown { get; }

    /// <summary>
    /// Gets the formatted creation timestamp for detail inspection.
    /// </summary>
    public string CreatedAtDisplay => Entry.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// <summary>
    /// Gets a value indicating whether the shortcut passed health checks cleanly.
    /// </summary>
    public bool IsHealthy => !IsHealthUnknown && HealthStatus == ShortcutHealthStatus.Healthy;

    /// <summary>
    /// Gets a value indicating whether the shortcut requires attention or repair.
    /// </summary>
    public bool IsBroken => !IsHealthUnknown && HealthStatus != ShortcutHealthStatus.Healthy;

    /// <summary>
    /// Gets a value indicating whether the entry is managed by Scoop.
    /// </summary>
    public bool IsScoopManaged => Entry.Owner == ShortcutOwner.ScoopManaged;

    /// <summary>
    /// Gets a value indicating whether the entry is user-managed.
    /// </summary>
    public bool IsUserCustom => Entry.Owner == ShortcutOwner.UserCustom;

    /// <summary>
    /// Gets a value indicating whether launch arguments are configured.
    /// </summary>
    public bool HasArguments => !string.IsNullOrWhiteSpace(Arguments);

    /// <summary>
    /// Gets a value indicating whether a custom working directory is configured.
    /// </summary>
    public bool HasWorkingDirectory => !string.IsNullOrWhiteSpace(WorkingDirectory);

    /// <summary>
    /// Gets a value indicating whether a custom icon path is configured.
    /// </summary>
    public bool HasIconPath => !string.IsNullOrWhiteSpace(IconPath);

    /// <summary>
    /// Gets a value indicating whether diagnostic detail text is available.
    /// </summary>
    public bool HasHealthDetail => !string.IsNullOrWhiteSpace(HealthDetail);

    /// <summary>
    /// Gets a value indicating whether the entry is associated with a Scoop app name.
    /// </summary>
    public bool HasScoopSource => !string.IsNullOrWhiteSpace(Entry.ScoopAppName);

    /// <summary>
    /// Gets formatted Scoop origin metadata when present.
    /// </summary>
    public string ScoopSourceDisplay => string.IsNullOrWhiteSpace(Entry.ScoopAppName)
        ? string.Empty
        : $"{Entry.ScoopAppName} ({Entry.ScoopScope ?? ShortcutScoopScope.User})";

    /// <summary>
    /// Gets the copyable headless CLI invocation command for launching this alias.
    /// </summary>
    public string CliLaunchCommand => $"winrack launch {AliasId}";
}
