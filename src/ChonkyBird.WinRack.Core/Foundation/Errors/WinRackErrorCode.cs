using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Foundation.Errors;

/// <summary>
/// Canonical machine-readable error codes shared across Core, Presentation, and CLI layers.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WinRackErrorCode>))]
public enum WinRackErrorCode
{
    /// <summary>
    /// Operation completed without errors.
    /// </summary>
    [JsonStringEnumMemberName("NONE")]
    None = 0,

    /// <summary>
    /// Input or domain state failed validation.
    /// </summary>
    [JsonStringEnumMemberName("VALIDATION_FAILED")]
    ValidationFailed = 1,

    /// <summary>
    /// Command-line arguments or options were invalid or missing.
    /// </summary>
    [JsonStringEnumMemberName("INVALID_ARGUMENTS")]
    InvalidArguments = 2,

    /// <summary>
    /// Shortcut alias did not satisfy the required naming pattern.
    /// </summary>
    [JsonStringEnumMemberName("INVALID_ALIAS")]
    InvalidAlias = 3,

    /// <summary>
    /// Multiple executable candidates matched and require explicit disambiguation.
    /// </summary>
    [JsonStringEnumMemberName("AMBIGUOUS_EXECUTABLE_CANDIDATE")]
    AmbiguousExecutableCandidate = 4,

    /// <summary>
    /// Requested action requires the interactive desktop UI (L3 policy boundary).
    /// </summary>
    [JsonStringEnumMemberName("REQUIRES_INTERACTIVE_GUI")]
    RequiresInteractiveGui = 5,

    /// <summary>
    /// UAC elevation was denied or cancelled by the user.
    /// </summary>
    [JsonStringEnumMemberName("ELEVATION_DENIED")]
    ElevationDenied = 6,

    /// <summary>
    /// Runtime package installation was intercepted because the SDK is managed by vfox.
    /// </summary>
    [JsonStringEnumMemberName("SDK_MANAGED_BY_VFOX")]
    SdkManagedByVfox = 7,

    /// <summary>
    /// Self-updating WinRack from inside its own running directory requires an external shell.
    /// </summary>
    [JsonStringEnumMemberName("SELF_UPDATE_REQUIRES_EXTERNAL_SHELL")]
    SelfUpdateRequiresExternalShell = 8,

    /// <summary>
    /// Cross-process domain lock could not be acquired within the timeout window.
    /// </summary>
    [JsonStringEnumMemberName("LOCK_BUSY")]
    LockBusy = 9,

    /// <summary>
    /// Requested alias is shadowed by an existing command on PATH.
    /// </summary>
    [JsonStringEnumMemberName("ALIAS_SHADOWED")]
    AliasShadowed = 10,

    /// <summary>
    /// Requested alias conflicts with a reserved Windows command name.
    /// </summary>
    [JsonStringEnumMemberName("RESERVED_COMMAND_CONFLICT")]
    ReservedCommandConflict = 11,

    /// <summary>
    /// The vfox executable could not be located.
    /// </summary>
    [JsonStringEnumMemberName("VFOX_NOT_FOUND")]
    VfoxNotFound = 12,

    /// <summary>
    /// Installed vfox version is below the minimum supported version.
    /// </summary>
    [JsonStringEnumMemberName("VFOX_VERSION_TOO_OLD")]
    VfoxVersionTooOld = 13,

    /// <summary>
    /// Windows Developer Mode is disabled and required for symlink creation.
    /// </summary>
    [JsonStringEnumMemberName("DEVELOPER_MODE_DISABLED")]
    DeveloperModeDisabled = 14,

    /// <summary>
    /// Shortcut target (such as MSI advertised or shell:AppsFolder) is unsupported.
    /// </summary>
    [JsonStringEnumMemberName("UNSUPPORTED_SHORTCUT_TARGET")]
    UnsupportedShortcutTarget = 15,

    /// <summary>
    /// External process or operation timed out before completion.
    /// </summary>
    [JsonStringEnumMemberName("PROCESS_TIMEOUT")]
    ProcessTimeout = 16,

    /// <summary>
    /// Configuration file schema version is newer than supported by this build.
    /// </summary>
    [JsonStringEnumMemberName("UNSUPPORTED_SCHEMA_VERSION")]
    UnsupportedSchemaVersion = 17,

    /// <summary>
    /// Configuration file could not be parsed and was backed up for recovery.
    /// </summary>
    [JsonStringEnumMemberName("CONFIG_CORRUPTED")]
    ConfigCorrupted = 18,

    /// <summary>
    /// Snapshot target was modified externally since capture, creating a rollback conflict.
    /// </summary>
    [JsonStringEnumMemberName("SNAPSHOT_CONFLICT")]
    SnapshotConflict = 19,

    /// <summary>
    /// Network request or remote metadata lookup failed.
    /// </summary>
    [JsonStringEnumMemberName("NETWORK_ERROR")]
    NetworkError = 20,

    /// <summary>
    /// An unexpected or general operational error occurred.
    /// </summary>
    [JsonStringEnumMemberName("GENERAL_ERROR")]
    GeneralError = 21,

    /// <summary>
    /// Operation was cancelled by the caller or via user interrupt.
    /// </summary>
    [JsonStringEnumMemberName("CANCELLED")]
    Cancelled = 22,
}

/// <summary>
/// Provides zero-reflection conversions for <see cref="WinRackErrorCode"/>.
/// </summary>
public static class WinRackErrorCodeExtensions
{
    /// <summary>
    /// Returns the canonical <c>UPPER_SNAKE_CASE</c> wire representation of the error code.
    /// </summary>
    /// <param name="code">The error code.</param>
    /// <returns>The <c>UPPER_SNAKE_CASE</c> identifier string.</returns>
    public static string ToCodeString(this WinRackErrorCode code) => code switch
    {
        WinRackErrorCode.None => "NONE",
        WinRackErrorCode.ValidationFailed => "VALIDATION_FAILED",
        WinRackErrorCode.InvalidArguments => "INVALID_ARGUMENTS",
        WinRackErrorCode.InvalidAlias => "INVALID_ALIAS",
        WinRackErrorCode.AmbiguousExecutableCandidate => "AMBIGUOUS_EXECUTABLE_CANDIDATE",
        WinRackErrorCode.RequiresInteractiveGui => "REQUIRES_INTERACTIVE_GUI",
        WinRackErrorCode.ElevationDenied => "ELEVATION_DENIED",
        WinRackErrorCode.SdkManagedByVfox => "SDK_MANAGED_BY_VFOX",
        WinRackErrorCode.SelfUpdateRequiresExternalShell => "SELF_UPDATE_REQUIRES_EXTERNAL_SHELL",
        WinRackErrorCode.LockBusy => "LOCK_BUSY",
        WinRackErrorCode.AliasShadowed => "ALIAS_SHADOWED",
        WinRackErrorCode.ReservedCommandConflict => "RESERVED_COMMAND_CONFLICT",
        WinRackErrorCode.VfoxNotFound => "VFOX_NOT_FOUND",
        WinRackErrorCode.VfoxVersionTooOld => "VFOX_VERSION_TOO_OLD",
        WinRackErrorCode.DeveloperModeDisabled => "DEVELOPER_MODE_DISABLED",
        WinRackErrorCode.UnsupportedShortcutTarget => "UNSUPPORTED_SHORTCUT_TARGET",
        WinRackErrorCode.ProcessTimeout => "PROCESS_TIMEOUT",
        WinRackErrorCode.UnsupportedSchemaVersion => "UNSUPPORTED_SCHEMA_VERSION",
        WinRackErrorCode.ConfigCorrupted => "CONFIG_CORRUPTED",
        WinRackErrorCode.SnapshotConflict => "SNAPSHOT_CONFLICT",
        WinRackErrorCode.NetworkError => "NETWORK_ERROR",
        WinRackErrorCode.GeneralError => "GENERAL_ERROR",
        WinRackErrorCode.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}
