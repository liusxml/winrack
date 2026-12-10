using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Identifies the operation domain that initiated a configuration rollback snapshot.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChangeTrigger>))]
public enum ChangeTrigger
{
    /// <summary>
    /// Baseline configuration optimization or checkup fix.
    /// </summary>
    [JsonStringEnumMemberName("CheckupBaseline")]
    CheckupBaseline = 0,

    /// <summary>
    /// WinRack application settings update.
    /// </summary>
    [JsonStringEnumMemberName("Settings")]
    Settings = 1,

    /// <summary>
    /// VersionFox (<c>config.yaml</c>) configuration mutation.
    /// </summary>
    [JsonStringEnumMemberName("VfoxConfig")]
    VfoxConfig = 2,

    /// <summary>
    /// Launcher host registration or classic Explorer context menu update.
    /// </summary>
    [JsonStringEnumMemberName("LauncherRegistry")]
    LauncherRegistry = 3,

    /// <summary>
    /// Explicit opt-in PowerShell <c>$PROFILE</c> managed fenced-block mutation.
    /// </summary>
    [JsonStringEnumMemberName("PowerShellProfile")]
    PowerShellProfile = 4,

    /// <summary>
    /// Terminal configuration update (such as Starship preset or PowerShell user environment toggles).
    /// </summary>
    [JsonStringEnumMemberName("TerminalConfig")]
    TerminalConfig = 5,

    /// <summary>
    /// Unified WinRack proxy preference persistence or sync to Scoop / <c>vfox</c>.
    /// </summary>
    [JsonStringEnumMemberName("UnifiedProxySync")]
    UnifiedProxySync = 6,
}

/// <summary>
/// Identifies the storage kind backed up inside a <see cref="ChangeSnapshotEntry"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SnapshotTargetKind>))]
public enum SnapshotTargetKind
{
    /// <summary>
    /// A UTF-8 JSON file on disk.
    /// </summary>
    [JsonStringEnumMemberName("JsonFile")]
    JsonFile = 0,

    /// <summary>
    /// A UTF-8 YAML file on disk.
    /// </summary>
    [JsonStringEnumMemberName("YamlFile")]
    YamlFile = 1,

    /// <summary>
    /// A Windows registry value under HKCU or an allowlisted managed HKLM key.
    /// </summary>
    [JsonStringEnumMemberName("RegistryValue")]
    RegistryValue = 2,

    /// <summary>
    /// A UTF-8 text or script file on disk (for example PowerShell <c>$PROFILE</c> or <c>starship.toml</c>).
    /// </summary>
    [JsonStringEnumMemberName("TextFile")]
    TextFile = 3,
}

/// <summary>
/// Captures the pre-change state and optional post-change hash for a single mutated resource.
/// </summary>
/// <param name="TargetKind">The resource storage kind.</param>
/// <param name="TargetPath">The full file path for file targets; <see langword="null"/> for registry targets.</param>
/// <param name="RegistryKey">The full registry key path (e.g. <c>HKCU\...</c>) for registry targets.</param>
/// <param name="ValueName">The registry value name for registry targets.</param>
/// <param name="ValueKind">The canonical <see cref="Microsoft.Win32.RegistryValueKind"/> name when present.</param>
/// <param name="ExistedBefore">Whether the file or registry value existed prior to the mutation.</param>
/// <param name="PreviousContent">The serialized prior file or registry value content when <paramref name="ExistedBefore"/> is <see langword="true"/>.</param>
/// <param name="PreviousHash">The SHA-256 hex digest of the prior state when <paramref name="ExistedBefore"/> is <see langword="true"/>.</param>
/// <param name="PostChangeHash">
/// Optional SHA-256 hex digest recorded after the mutation. An empty string (<c>""</c>) indicates an expected absent/deleted state;
/// <see langword="null"/> falls back to <paramref name="PreviousHash"/> during conflict checks.
/// </param>
public sealed record ChangeSnapshotEntry(
    SnapshotTargetKind TargetKind,
    string? TargetPath,
    string? RegistryKey,
    string? ValueName,
    string? ValueKind,
    bool ExistedBefore,
    string? PreviousContent,
    string? PreviousHash,
    string? PostChangeHash = null);

/// <summary>
/// Represents a multi-entry rollback snapshot stored in <c>snapshots/&lt;timestamp&gt;-&lt;id&gt;.json</c>.
/// </summary>
/// <param name="SchemaVersion">The snapshot schema version (currently <c>1</c>).</param>
/// <param name="SnapshotId">The validated unique snapshot identifier.</param>
/// <param name="CreatedAtUtc">The UTC creation timestamp.</param>
/// <param name="Trigger">The feature domain trigger that created the snapshot.</param>
/// <param name="SourceSummary">Human-readable summary of the mutation recorded in the snapshot.</param>
/// <param name="Entries">Ordered entries captured in the snapshot.</param>
public sealed record ChangeSnapshot(
    int SchemaVersion,
    string SnapshotId,
    DateTimeOffset CreatedAtUtc,
    ChangeTrigger Trigger,
    string SourceSummary,
    IReadOnlyList<ChangeSnapshotEntry> Entries)
{
    /// <summary>
    /// The supported snapshot document schema version.
    /// </summary>
    public const int CurrentSchemaVersion = 1;
}

/// <summary>
/// Describes an external modification detected before executing a snapshot rollback.
/// </summary>
/// <param name="TargetKind">The conflicting resource kind.</param>
/// <param name="TargetDisplay">Display path or registry identifier of the conflicting resource.</param>
/// <param name="ExpectedHash">Expected SHA-256 hash (or empty string if expected absent).</param>
/// <param name="ActualHash">Observed SHA-256 hash on disk/registry (or <see langword="null"/> if absent).</param>
/// <param name="Reason">Explanation of the detected drift.</param>
public sealed record RollbackConflict(
    SnapshotTargetKind TargetKind,
    string TargetDisplay,
    string? ExpectedHash,
    string? ActualHash,
    string Reason);
