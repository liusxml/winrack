using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Elevation;

/// <summary>
/// Closed allowlist of privileged system actions executable over the restricted ACL UAC named pipe.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ElevatedActionKind>))]
public enum ElevatedActionKind
{
    /// <summary>
    /// Enable or disable NTFS long paths (<c>LongPathsEnabled</c>) in <c>HKLM</c>.
    /// </summary>
    [JsonStringEnumMemberName("set_long_paths")]
    SetLongPaths = 0,

    /// <summary>
    /// Enable or disable Windows Developer Mode (<c>AllowDevelopmentWithoutDevLicense</c>) in <c>HKLM</c>.
    /// </summary>
    [JsonStringEnumMemberName("set_developer_mode")]
    SetDeveloperMode = 1,

    /// <summary>
    /// Add a manually triggered Windows Defender directory exclusion for a validated Scoop root directory.
    /// </summary>
    [JsonStringEnumMemberName("add_defender_exclusion")]
    AddDefenderExclusion = 2,
}

/// <summary>
/// Initial authentication frame sent by the elevated worker to the non-elevated host over the named pipe.
/// </summary>
/// <param name="TokenHex">64-character lowercase hexadecimal representation of the 256-bit one-time token.</param>
/// <param name="WorkerPid">Operating-system process ID reported by the worker process.</param>
public sealed record ElevatedHandshakeFrame(string TokenHex, int WorkerPid);

/// <summary>
/// Command payload sent from the non-elevated host to the authenticated elevated worker.
/// </summary>
/// <param name="Kind">Allowlisted elevated operation kind.</param>
/// <param name="Enabled">Desired boolean state for switch actions (<see cref="ElevatedActionKind.SetLongPaths"/> and <see cref="ElevatedActionKind.SetDeveloperMode"/>).</param>
/// <param name="TargetPath">Validated directory path for <see cref="ElevatedActionKind.AddDefenderExclusion"/>.</param>
/// <param name="DeleteValue">When <see langword="true"/>, deletes the target allowlisted <c>HKLM</c> switch value when it did not exist prior to modification.</param>
public sealed record ElevatedActionRequest(
    [property: JsonRequired] ElevatedActionKind Kind,
    bool? Enabled = null,
    string? TargetPath = null,
    bool DeleteValue = false);

/// <summary>
/// Result frame returned by the elevated worker upon completing or rejecting an action.
/// </summary>
/// <param name="Success">Whether the elevated operation succeeded.</param>
/// <param name="ErrorCode">Canonical WinRack error code when <paramref name="Success"/> is <see langword="false"/>.</param>
/// <param name="Detail">Optional redacted failure diagnostic detail.</param>
public sealed record ElevatedActionResponse(
    bool Success,
    WinRackErrorCode ErrorCode = WinRackErrorCode.None,
    string? Detail = null);
