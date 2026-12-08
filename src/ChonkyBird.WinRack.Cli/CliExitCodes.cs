using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Cli;

/// <summary>
/// Canonical process exit codes returned by the WinRack synchronous CLI.
/// </summary>
public static class CliExitCodes
{
    /// <summary>
    /// Exit code indicating the command succeeded (<c>0</c>).
    /// </summary>
    public const int Success = 0;

    /// <summary>
    /// Exit code indicating a general failure (<c>1</c>).
    /// </summary>
    public const int GeneralFailure = 1;

    /// <summary>
    /// Exit code indicating invalid command-line arguments or validation errors (<c>2</c>).
    /// </summary>
    public const int InvalidArguments = 2;

    /// <summary>
    /// Exit code indicating a policy or interactive UI boundary failure (<c>3</c>).
    /// </summary>
    public const int PolicyOrGuiRequired = 3;

    /// <summary>
    /// Exit code indicating a cross-process domain lock contention timeout (<c>4</c>).
    /// </summary>
    public const int LockBusy = 4;

    /// <summary>
    /// Exit code indicating cancellation via <c>Ctrl+C</c> / <c>SIGINT</c> (<c>130</c>).
    /// </summary>
    public const int Cancelled = 130;

    /// <summary>
    /// Maps a <see cref="WinRackErrorCode"/> to its documented CLI process exit code.
    /// </summary>
    /// <param name="errorCode">Canonical core error code.</param>
    /// <returns>Corresponding exit code (<c>0</c>, <c>1</c>, <c>2</c>, <c>3</c>, <c>4</c>, or <c>130</c>).</returns>
    public static int FromErrorCode(WinRackErrorCode errorCode) => errorCode switch
    {
        WinRackErrorCode.None => Success,
        WinRackErrorCode.ValidationFailed
            or WinRackErrorCode.InvalidArguments
            or WinRackErrorCode.InvalidAlias
            or WinRackErrorCode.AmbiguousExecutableCandidate => InvalidArguments,
        WinRackErrorCode.RequiresInteractiveGui
            or WinRackErrorCode.ElevationDenied
            or WinRackErrorCode.SdkManagedByVfox
            or WinRackErrorCode.SelfUpdateRequiresExternalShell => PolicyOrGuiRequired,
        WinRackErrorCode.LockBusy => LockBusy,
        WinRackErrorCode.Cancelled => Cancelled,
        WinRackErrorCode.AliasShadowed
            or WinRackErrorCode.ReservedCommandConflict
            or WinRackErrorCode.VfoxNotFound
            or WinRackErrorCode.VfoxVersionTooOld
            or WinRackErrorCode.DeveloperModeDisabled
            or WinRackErrorCode.UnsupportedShortcutTarget
            or WinRackErrorCode.ProcessTimeout
            or WinRackErrorCode.UnsupportedSchemaVersion
            or WinRackErrorCode.ConfigCorrupted
            or WinRackErrorCode.SnapshotConflict
            or WinRackErrorCode.NetworkError
            or WinRackErrorCode.GeneralError
            or _ => GeneralFailure,
    };
}
