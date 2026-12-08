using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Identifies the executing WinRack process role for per-role logging and audit sharding.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProcessRole>))]
public enum ProcessRole
{
    /// <summary>
    /// Desktop WinUI application process (<c>WinRack.App.exe</c>).
    /// </summary>
    [JsonStringEnumMemberName("Gui")]
    Gui = 0,

    /// <summary>
    /// Synchronous command-line host process (<c>winrack.exe</c>).
    /// </summary>
    [JsonStringEnumMemberName("Cli")]
    Cli = 1,

    /// <summary>
    /// Elevated UAC worker process (<c>WinRack.App.exe --elevated-worker</c>).
    /// </summary>
    [JsonStringEnumMemberName("Uac")]
    Uac = 2,
}

/// <summary>
/// Provides helper conversions for <see cref="ProcessRole"/>.
/// </summary>
public static class ProcessRoleExtensions
{
    /// <summary>
    /// Returns the lowercase filename token corresponding to the specified process role.
    /// </summary>
    /// <param name="role">The process role.</param>
    /// <returns><c>"gui"</c>, <c>"cli"</c>, or <c>"uac"</c>.</returns>
    public static string ToFileToken(this ProcessRole role) => role switch
    {
        ProcessRole.Gui => "gui",
        ProcessRole.Cli => "cli",
        ProcessRole.Uac => "uac",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };
}
