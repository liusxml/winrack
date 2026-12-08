using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Localization;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Selects the application color theme preference stored in <c>settings.json</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WinRackTheme>))]
public enum WinRackTheme
{
    /// <summary>
    /// Follow the current Windows system theme preference.
    /// </summary>
    [JsonStringEnumMemberName("system")]
    System = 0,

    /// <summary>
    /// Force the light application theme.
    /// </summary>
    [JsonStringEnumMemberName("light")]
    Light = 1,

    /// <summary>
    /// Force the dark application theme.
    /// </summary>
    [JsonStringEnumMemberName("dark")]
    Dark = 2,
}

/// <summary>
/// Represents the last persisted desktop main window bounds and maximize state.
/// </summary>
/// <param name="X">Window left coordinate in device pixels.</param>
/// <param name="Y">Window top coordinate in device pixels.</param>
/// <param name="Width">Window width in device pixels.</param>
/// <param name="Height">Window height in device pixels.</param>
/// <param name="IsMaximized">Whether the window was maximized when saved.</param>
public sealed record WindowPlacementRecord(
    int X,
    int Y,
    int Width,
    int Height,
    bool IsMaximized);

/// <summary>
/// Persistent application settings stored in <c>settings.json</c>.
/// </summary>
public sealed record WinRackSettings
{
    /// <summary>
    /// The highest supported <c>settings.json</c> schema version.
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Gets the schema version of the settings document.
    /// </summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>
    /// Gets a value indicating whether initial onboarding has been completed.
    /// </summary>
    public bool HasCompletedOnboarding { get; init; }

    /// <summary>
    /// Gets the selected UI theme preference.
    /// </summary>
    public WinRackTheme Theme { get; init; } = WinRackTheme.System;

    /// <summary>
    /// Gets the selected UI language preference.
    /// </summary>
    public WinRackLanguage Language { get; init; } = WinRackLanguage.System;

    /// <summary>
    /// Gets a value indicating whether the single-select classic Explorer context menu is enabled.
    /// </summary>
    public bool EnableClassicContextMenu { get; init; }

    /// <summary>
    /// Gets the list of Checkup rule identifiers explicitly dismissed by the user.
    /// </summary>
    public IReadOnlyList<string> DismissedCheckupRuleIds { get; init; } = [];

    /// <summary>
    /// Gets the optional custom Scoop root path override.
    /// </summary>
    public string? CustomScoopRoot { get; init; }

    /// <summary>
    /// Gets the optional custom <c>vfox</c> home directory override.
    /// </summary>
    public string? CustomVfoxHome { get; init; }

    /// <summary>
    /// Gets the optional saved desktop window placement record.
    /// </summary>
    public WindowPlacementRecord? WindowPlacement { get; init; }

    /// <summary>
    /// Creates a new <see cref="WinRackSettings"/> instance populated with default values.
    /// </summary>
    /// <returns>Default settings for schema version 1.</returns>
    public static WinRackSettings CreateDefault() => new();
}

/// <summary>
/// Represents the outcome of loading <c>settings.json</c>, including corruption recovery metadata.
/// </summary>
/// <param name="Settings">The effective loaded or default settings instance.</param>
/// <param name="RecoveredFromCorruption">Whether a corrupt settings file was backed up and replaced with defaults.</param>
/// <param name="CorruptBackupPath">The <c>.corrupt-*.bak</c> backup path created during recovery, if applicable.</param>
public sealed record SettingsLoadResult(
    WinRackSettings Settings,
    bool RecoveredFromCorruption = false,
    string? CorruptBackupPath = null);
