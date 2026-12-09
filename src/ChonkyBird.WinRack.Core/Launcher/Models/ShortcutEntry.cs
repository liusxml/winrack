using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Launcher.Models;

/// <summary>
/// Identifies whether a managed shortcut entry was registered automatically for a Scoop app or manually by the user.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShortcutOwner>))]
public enum ShortcutOwner
{
    /// <summary>
    /// Bound to an installed Scoop application; eligible for automatic dead-link reconciliation.
    /// </summary>
    [JsonStringEnumMemberName("ScoopManaged")]
    ScoopManaged = 0,

    /// <summary>
    /// Added manually by the user (GUI, drag-and-drop, desktop import, or Explorer context menu); never auto-deleted.
    /// </summary>
    [JsonStringEnumMemberName("UserCustom")]
    UserCustom = 1,
}

/// <summary>
/// Identifies the Scoop installation scope associated with a <see cref="ShortcutOwner.ScoopManaged"/> shortcut.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShortcutScoopScope>))]
public enum ShortcutScoopScope
{
    /// <summary>
    /// Current-user Scoop installation scope.
    /// </summary>
    [JsonStringEnumMemberName("User")]
    User = 0,

    /// <summary>
    /// Machine-wide global Scoop installation scope.
    /// </summary>
    [JsonStringEnumMemberName("Global")]
    Global = 1,
}

/// <summary>
/// Identifies the target kind launched by a WinRack <c>run/</c> shortcut.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShortcutTargetKind>))]
public enum ShortcutTargetKind
{
    /// <summary>
    /// Local executable or script launched via a <c>.lnk</c> shortcut.
    /// </summary>
    [JsonStringEnumMemberName("Executable")]
    Executable = 0,

    /// <summary>
    /// Local directory opened via Explorer from a <c>.lnk</c> shortcut.
    /// </summary>
    [JsonStringEnumMemberName("Directory")]
    Directory = 1,

    /// <summary>
    /// Web URL opened via an <c>http</c> or <c>https</c> <c>.url</c> internet shortcut.
    /// </summary>
    [JsonStringEnumMemberName("Url")]
    Url = 2,
}

/// <summary>
/// Represents the read-only health diagnostic status of a registered <see cref="ShortcutEntry"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShortcutHealthStatus>))]
public enum ShortcutHealthStatus
{
    /// <summary>
    /// Both the managed shortcut file and its resolved target are valid and consistent.
    /// </summary>
    [JsonStringEnumMemberName("Healthy")]
    Healthy = 0,

    /// <summary>
    /// The underlying target executable, directory, or URL is missing or invalid.
    /// </summary>
    [JsonStringEnumMemberName("TargetMissing")]
    TargetMissing = 1,

    /// <summary>
    /// The <c>.lnk</c> or <c>.url</c> file in <c>run/</c> is missing or unreadable.
    /// </summary>
    [JsonStringEnumMemberName("ShortcutFileMissing")]
    ShortcutFileMissing = 2,

    /// <summary>
    /// The shortcut file on disk points to a different target than recorded in <c>shortcuts.json</c>.
    /// </summary>
    [JsonStringEnumMemberName("TargetMismatch")]
    TargetMismatch = 3,

    /// <summary>
    /// Target existence could not be confirmed due to access restrictions or I/O availability errors;
    /// preserved for diagnosis rather than auto-pruned.
    /// </summary>
    [JsonStringEnumMemberName("TargetInaccessible")]
    TargetInaccessible = 4,
}

/// <summary>
/// Persistent manifest entry describing a single WinRack <c>Win + R</c> alias in <c>shortcuts.json</c>.
/// </summary>
/// <param name="AliasId">Unique 32-character lowercase GUID without hyphens.</param>
/// <param name="Alias">Command alias matching <c>^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$</c>.</param>
/// <param name="Owner">Ownership mode controlling whether reconciler cleanup applies.</param>
/// <param name="ScoopScope">Required Scoop installation scope when <paramref name="Owner"/> is <see cref="ShortcutOwner.ScoopManaged"/>; optional (<see langword="null"/>) for <see cref="ShortcutOwner.UserCustom"/>.</param>
/// <param name="ScoopAppName">Required Scoop package name when <paramref name="Owner"/> is <see cref="ShortcutOwner.ScoopManaged"/>; optional (<see langword="null"/>) for <see cref="ShortcutOwner.UserCustom"/>.</param>
/// <param name="Kind">Target classification (<see cref="ShortcutTargetKind"/>).</param>
/// <param name="TargetPath">Local executable/directory path or HTTP(S) URL target.</param>
/// <param name="Arguments">Optional command-line arguments for executable shortcuts.</param>
/// <param name="WorkingDirectory">Optional working directory for executable shortcuts.</param>
/// <param name="IconPath">Optional custom icon path override.</param>
/// <param name="CreatedAtUtc">UTC timestamp when the entry was created.</param>
public sealed record ShortcutEntry(
    string AliasId,
    string Alias,
    ShortcutOwner Owner,
    ShortcutScoopScope? ScoopScope,
    string? ScoopAppName,
    ShortcutTargetKind Kind,
    string TargetPath,
    string? Arguments,
    string? WorkingDirectory,
    string? IconPath,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Root JSON document persisted at <c>&lt;WinRackHome&gt;\shortcuts.json</c>.
/// </summary>
/// <param name="SchemaVersion">Document schema version (currently <c>1</c>).</param>
/// <param name="Items">Ordered list of registered shortcut entries.</param>
public sealed record ShortcutsDocument(
    int SchemaVersion,
    IReadOnlyList<ShortcutEntry> Items)
{
    /// <summary>
    /// Supported <c>shortcuts.json</c> schema version.
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Creates an empty version-1 <see cref="ShortcutsDocument"/>.
    /// </summary>
    /// <returns>An empty shortcuts catalog document.</returns>
    public static ShortcutsDocument CreateEmpty() => new(CurrentSchemaVersion, []);
}

/// <summary>
/// Represents the outcome of loading <c>shortcuts.json</c>, including read-only degraded corruption recovery state.
/// </summary>
/// <param name="Document">Loaded catalog document, or an empty fallback when degraded.</param>
/// <param name="IsReadOnlyDegraded">
/// <see langword="true"/> when corruption recovery placed the catalog into read-only mode so automated writes
/// cannot silently overwrite the backed-up data.
/// </param>
/// <param name="CorruptBackupPath">Full path to the <c>shortcuts.corrupt-*.bak</c> file if corruption recovery occurred.</param>
/// <param name="DiagnosticDetail">Optional parser or recovery detail message.</param>
public sealed record ShortcutCatalogLoadResult(
    ShortcutsDocument Document,
    bool IsReadOnlyDegraded = false,
    string? CorruptBackupPath = null,
    string? DiagnosticDetail = null);

/// <summary>
/// Input request payload for creating or updating a WinRack shortcut entry and its <c>run/</c> file.
/// </summary>
/// <param name="Alias">Command alias (1-32 characters).</param>
/// <param name="Kind">Target classification.</param>
/// <param name="TargetPath">Local executable/directory path or HTTP(S) URL.</param>
/// <param name="Owner">Ownership mode (<see cref="ShortcutOwner.UserCustom"/> or <see cref="ShortcutOwner.ScoopManaged"/>).</param>
/// <param name="ScoopScope">Required Scoop scope when <paramref name="Owner"/> is <see cref="ShortcutOwner.ScoopManaged"/>; optional (<see langword="null"/>) for <see cref="ShortcutOwner.UserCustom"/>.</param>
/// <param name="ScoopAppName">Required Scoop package name when <paramref name="Owner"/> is <see cref="ShortcutOwner.ScoopManaged"/>; optional (<see langword="null"/>) for <see cref="ShortcutOwner.UserCustom"/>.</param>
/// <param name="Arguments">Optional launch arguments for executable targets.</param>
/// <param name="WorkingDirectory">Optional working directory for executable targets.</param>
/// <param name="IconPath">Optional custom icon path.</param>
/// <param name="AllowShadowedAlias">When <see langword="true"/>, permits saving an alias that shadows an existing <c>PATH</c> command.</param>
public sealed record ShortcutUpsertRequest(
    string Alias,
    ShortcutTargetKind Kind,
    string TargetPath,
    ShortcutOwner Owner = ShortcutOwner.UserCustom,
    ShortcutScoopScope? ScoopScope = null,
    string? ScoopAppName = null,
    string? Arguments = null,
    string? WorkingDirectory = null,
    string? IconPath = null,
    bool AllowShadowedAlias = false);

/// <summary>
/// Read-only diagnostic status describing one entry in <c>shortcuts.json</c>.
/// </summary>
/// <param name="Entry">The manifest entry inspected.</param>
/// <param name="Status">Observed health status.</param>
/// <param name="ShortcutFilePath">Expected path to <c>run/&lt;alias&gt;.lnk</c> or <c>.url</c>.</param>
/// <param name="ActualFileTarget">Actual target extracted from the on-disk shortcut file, if readable.</param>
/// <param name="Detail">Optional human-readable diagnostic reason.</param>
public sealed record ShortcutDiagnosticItem(
    ShortcutEntry Entry,
    ShortcutHealthStatus Status,
    string ShortcutFilePath,
    string? ActualFileTarget = null,
    string? Detail = null);

/// <summary>
/// Summary produced by <c>ShortcutReconciler</c> after pruning orphaned <see cref="ShortcutOwner.ScoopManaged"/> entries.
/// </summary>
/// <param name="RemovedScoopManagedEntries">Broken Scoop-managed entries removed from the catalog and <c>run/</c>.</param>
/// <param name="PreservedBrokenUserEntries">Broken user-custom entries intentionally preserved for manual inspection.</param>
/// <param name="HealthyCount">Count of healthy entries remaining in the catalog.</param>
/// <param name="PreservedManagedDiscrepancies">
/// Scoop-managed entries whose target was missing but whose shortcut file in <c>run/</c> was modified or unreadable
/// and therefore preserved instead of deleted.
/// </param>
public sealed record ShortcutReconcileResult(
    IReadOnlyList<ShortcutEntry> RemovedScoopManagedEntries,
    IReadOnlyList<ShortcutDiagnosticItem> PreservedBrokenUserEntries,
    int HealthyCount,
    IReadOnlyList<ShortcutDiagnosticItem>? PreservedManagedDiscrepancies = null);

/// <summary>
/// Parsed metadata extracted from an on-disk <c>.lnk</c> or <c>.url</c> file.
/// </summary>
/// <param name="Kind">Inferred shortcut target kind.</param>
/// <param name="TargetPath">Expanded and normalized target path or URL.</param>
/// <param name="Arguments">Optional launch arguments.</param>
/// <param name="WorkingDirectory">Optional working directory.</param>
/// <param name="IconPath">Optional icon path.</param>
/// <param name="IconIndex">Icon index inside <paramref name="IconPath"/>.</param>
/// <param name="WasExpandedFromEnvVar"><see langword="true"/> if environment variables were expanded from an <c>EXP_SZ_LINK</c> block or raw path.</param>
/// <param name="WasNormalizedToScoopCurrent"><see langword="true"/> if a Scoop versioned path was normalized back to the <c>current</c> junction.</param>
public sealed record NativeShortcutMetadata(
    ShortcutTargetKind Kind,
    string TargetPath,
    string? Arguments,
    string? WorkingDirectory,
    string? IconPath,
    int IconIndex,
    bool WasExpandedFromEnvVar,
    bool WasNormalizedToScoopCurrent);
