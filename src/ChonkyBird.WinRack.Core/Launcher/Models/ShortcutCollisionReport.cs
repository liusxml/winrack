using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Launcher.Models;

/// <summary>
/// Classifies why a candidate WinRack launcher alias conflicts or fails validation.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AliasCollisionKind>))]
public enum AliasCollisionKind
{
    /// <summary>
    /// No validation error or PATH collision was detected.
    /// </summary>
    [JsonStringEnumMemberName("None")]
    None = 0,

    /// <summary>
    /// Alias violated naming rules (<c>^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$</c> without trailing dot).
    /// </summary>
    [JsonStringEnumMemberName("InvalidFormat")]
    InvalidFormat = 1,

    /// <summary>
    /// Alias conflicts with a reserved Windows built-in command, DOS device, or protected tool name.
    /// </summary>
    [JsonStringEnumMemberName("ReservedWindowsCommand")]
    ReservedWindowsCommand = 2,

    /// <summary>
    /// Alias is already registered in WinRack's managed shortcut catalog.
    /// </summary>
    [JsonStringEnumMemberName("DuplicateCatalogAlias")]
    DuplicateCatalogAlias = 3,

    /// <summary>
    /// Alias is shadowed by an executable already present on effective Windows <c>PATH</c>.
    /// </summary>
    [JsonStringEnumMemberName("ShadowedByPath")]
    ShadowedByPath = 4,
}

/// <summary>
/// Diagnostic report describing whether a launcher alias is valid or collides with reserved/existing commands.
/// </summary>
/// <param name="Alias">Evaluated alias candidate (trimmed).</param>
/// <param name="Kind">Detected collision classification.</param>
/// <param name="ErrorCode">Canonical WinRack error code (<see cref="WinRackErrorCode.None"/> when valid).</param>
/// <param name="ShadowingPaths">Matching executable paths found on <c>PATH</c> when <paramref name="Kind"/> is <see cref="AliasCollisionKind.ShadowedByPath"/>.</param>
/// <param name="Detail">Optional human-readable explanation.</param>
public sealed record ShortcutCollisionReport(
    string Alias,
    AliasCollisionKind Kind,
    WinRackErrorCode ErrorCode,
    IReadOnlyList<string> ShadowingPaths,
    string? Detail = null)
{
    /// <summary>
    /// Gets a value indicating whether any validation failure or PATH shadow was found.
    /// </summary>
    public bool HasCollision => Kind != AliasCollisionKind.None;

    /// <summary>
    /// Gets a value indicating whether the collision is a hard block that cannot be overridden with force.
    /// </summary>
    public bool IsHardBlock => Kind is AliasCollisionKind.InvalidFormat
        or AliasCollisionKind.ReservedWindowsCommand
        or AliasCollisionKind.DuplicateCatalogAlias;
}
