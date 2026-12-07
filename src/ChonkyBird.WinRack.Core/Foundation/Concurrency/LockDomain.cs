using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Foundation.Concurrency;

/// <summary>
/// Identifies the cross-process lock domains ordered from lowest to highest acquisition rank.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LockDomain>))]
public enum LockDomain
{
    /// <summary>
    /// WinRack application settings domain (<c>settings.json</c>).
    /// </summary>
    [JsonStringEnumMemberName("Settings")]
    Settings = 0,

    /// <summary>
    /// Scoop workspace, config, and catalog domain.
    /// </summary>
    [JsonStringEnumMemberName("Scoop")]
    Scoop = 1,

    /// <summary>
    /// VersionFox (vfox) configuration, SDKs, and aliases domain.
    /// </summary>
    [JsonStringEnumMemberName("Vfox")]
    Vfox = 2,

    /// <summary>
    /// WinRack Run launcher shortcuts and host registration domain.
    /// </summary>
    [JsonStringEnumMemberName("Launcher")]
    Launcher = 3,
}

/// <summary>
/// Provides helper conversions for <see cref="LockDomain"/>.
/// </summary>
public static class LockDomainExtensions
{
    /// <summary>
    /// Returns the lowercase lock file token for the specified domain.
    /// </summary>
    /// <param name="domain">The lock domain.</param>
    /// <returns>The lowercase filename stem for the lock file.</returns>
    public static string ToFileToken(this LockDomain domain) => domain switch
    {
        LockDomain.Settings => "settings",
        LockDomain.Scoop => "scoop",
        LockDomain.Vfox => "vfox",
        LockDomain.Launcher => "launcher",
        _ => throw new ArgumentOutOfRangeException(nameof(domain), domain, null),
    };
}
