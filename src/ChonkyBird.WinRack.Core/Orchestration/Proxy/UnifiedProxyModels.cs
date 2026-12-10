using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Redacted, read-only snapshot of the current WinRack unified proxy preference alongside Scoop and <c>vfox</c> proxy state.
/// Raw credentials are never surfaced in display properties.
/// </summary>
/// <param name="ScoopDetected"><see langword="true"/> when a local Scoop root or <c>config.json</c> is present.</param>
/// <param name="ScoopConfigPath">Resolved local path to Scoop's <c>config.json</c>.</param>
/// <param name="ScoopProxyEnabled"><see langword="true"/> when Scoop has an active proxy setting (excluding <c>none</c>).</param>
/// <param name="ScoopProxyDisplay">Secret-redacted Scoop proxy value for UI display, or <see langword="null"/> when disabled.</param>
/// <param name="ScoopUsesSystemSentinel"><see langword="true"/> when Scoop uses <c>default</c> or <c>currentuser</c>.</param>
/// <param name="VfoxDetected"><see langword="true"/> when <c>vfox</c> executable, home directory, or <c>config.yaml</c> is present.</param>
/// <param name="VfoxConfigPath">Resolved local path to <c>vfox</c>'s user <c>config.yaml</c>, if available.</param>
/// <param name="VfoxProxyEnabled"><see langword="true"/> when <c>vfox</c> <c>proxy.enable</c> is enabled.</param>
/// <param name="VfoxProxyDisplay">Secret-redacted <c>vfox</c> <c>proxy.url</c> (including saved URL when disabled), or <see langword="null"/>.</param>
/// <param name="IsAligned">
/// <see langword="true"/> when both detected engines agree on enabled state and normalized proxy endpoint,
/// or when at most one engine is detected.
/// </param>
/// <param name="EffectiveEndpointDisplay">
/// Primary secret-redacted proxy endpoint for summary cards (active endpoint if enabled, otherwise saved endpoint),
/// or <see langword="null"/> if neither engine has an endpoint configured.
/// </param>
/// <param name="WinRackMode">Current unified proxy mode saved in WinRack <c>settings.json</c> (defaults to <see cref="WinRackProxyMode.System"/>).</param>
/// <param name="WinRackProxyDisplay">Secret-redacted custom proxy URL stored in WinRack <c>settings.json</c>, if any.</param>
/// <param name="ScoopSyncedWithWinRack"><see langword="true"/> when Scoop matches WinRack's unified proxy preference (or Scoop is not detected).</param>
/// <param name="VfoxSyncedWithWinRack"><see langword="true"/> when <c>vfox</c> matches WinRack's unified proxy preference (or <c>vfox</c> is not detected).</param>
/// <param name="HasScoopSocksCompatibilityWarning"><see langword="true"/> when a SOCKS proxy scheme is configured that Scoop's built-in PowerShell HTTP client may not support uniformly.</param>
/// <param name="ScoopUsesExplicitNone"><see langword="true"/> when Scoop <c>config.json</c> explicitly sets <c>"proxy": "none"</c>.</param>
public sealed record UnifiedProxySnapshot(
    bool ScoopDetected,
    string? ScoopConfigPath,
    bool ScoopProxyEnabled,
    string? ScoopProxyDisplay,
    bool ScoopUsesSystemSentinel,
    bool VfoxDetected,
    string? VfoxConfigPath,
    bool VfoxProxyEnabled,
    string? VfoxProxyDisplay,
    bool IsAligned,
    string? EffectiveEndpointDisplay,
    WinRackProxyMode WinRackMode = WinRackProxyMode.System,
    string? WinRackProxyDisplay = null,
    bool ScoopSyncedWithWinRack = true,
    bool VfoxSyncedWithWinRack = true,
    bool HasScoopSocksCompatibilityWarning = false,
    bool ScoopUsesExplicitNone = false);

/// <summary>
/// Describes a unified proxy preference save and optional sync into Scoop (<c>config.json</c>) and <c>vfox</c> (<c>config.yaml</c>).
/// </summary>
/// <param name="Mode">Selected unified proxy mode (<see cref="WinRackProxyMode.System"/>, <see cref="WinRackProxyMode.None"/>, or <see cref="WinRackProxyMode.Custom"/>).</param>
/// <param name="CustomProxyUrl">
/// Optional custom proxy endpoint URL when <paramref name="Mode"/> is <see cref="WinRackProxyMode.Custom"/>.
/// When blank in custom mode, WinRack reuses the previously stored DPAPI-protected custom proxy URL if available.
/// </param>
/// <param name="SyncToScoop"><see langword="true"/> to immediately sync the saved preference into Scoop <c>config.json</c>.</param>
/// <param name="SyncToVfox"><see langword="true"/> to immediately sync the saved preference into <c>vfox</c> <c>config.yaml</c>.</param>
/// <param name="ClearSavedUrlWhenDisabled">
/// When <paramref name="Mode"/> is not <see cref="WinRackProxyMode.Custom"/>, clears saved DPAPI ciphertext in
/// <c>settings.json</c> and <c>vfox</c> <c>proxy.url</c> instead of preserving them for later re-enable.
/// </param>
public sealed record UnifiedProxySaveRequest(
    WinRackProxyMode Mode,
    string? CustomProxyUrl = null,
    bool SyncToScoop = true,
    bool SyncToVfox = true,
    bool ClearSavedUrlWhenDisabled = false);

/// <summary>
/// Describes a unified proxy update targeting Scoop (<c>config.json</c>), <c>vfox</c> (<c>config.yaml</c>), or both.
/// </summary>
/// <param name="Enable"><see langword="true"/> to enable proxy on selected engines; <see langword="false"/> to disable.</param>
/// <param name="ProxyUrl">
/// Optional proxy endpoint URL (for example <c>http://127.0.0.1:7890</c>, <c>127.0.0.1:7890</c>, or
/// <c>socks5://127.0.0.1:1080</c>). When <paramref name="Enable"/> is <see langword="true"/> and this value is blank,
/// existing saved endpoints are preserved or reused across engines.
/// </param>
/// <param name="ApplyToScoop"><see langword="true"/> to update Scoop's <c>config.json</c>.</param>
/// <param name="ApplyToVfox"><see langword="true"/> to update <c>vfox</c>'s <c>config.yaml</c>.</param>
/// <param name="ClearSavedUrl">
/// When <paramref name="Enable"/> is <see langword="false"/> and <paramref name="ApplyToVfox"/> is <see langword="true"/>,
/// clears <c>vfox</c>'s saved <c>proxy.url</c> instead of preserving it.
/// </param>
public sealed record UnifiedProxyApplyRequest(
    bool Enable,
    string? ProxyUrl,
    bool ApplyToScoop,
    bool ApplyToVfox,
    bool ClearSavedUrl = false);

/// <summary>
/// Summarizes the outcome of applying or syncing a unified proxy mutation across WinRack settings, Scoop, and <c>vfox</c>.
/// </summary>
/// <param name="Snapshot">Refreshed redacted snapshot after applying all attempted updates.</param>
/// <param name="ScoopUpdated"><see langword="true"/> when Scoop's <c>config.json</c> was updated.</param>
/// <param name="VfoxUpdated"><see langword="true"/> when <c>vfox</c>'s <c>config.yaml</c> was updated.</param>
/// <param name="ScoopFailure">Structured Scoop write failure, if any.</param>
/// <param name="VfoxFailure">Structured <c>vfox</c> write failure, if any.</param>
/// <param name="SettingsUpdated"><see langword="true"/> when WinRack's <c>settings.json</c> unified proxy record was updated.</param>
/// <param name="SettingsFailure">Structured WinRack settings write failure, if any.</param>
/// <param name="HasScoopSocksCompatibilityWarning"><see langword="true"/> when the applied custom proxy uses a SOCKS scheme with limited Scoop compatibility.</param>
public sealed record UnifiedProxyApplyResult(
    UnifiedProxySnapshot Snapshot,
    bool ScoopUpdated,
    bool VfoxUpdated,
    WinRackFailure? ScoopFailure,
    WinRackFailure? VfoxFailure,
    bool SettingsUpdated = false,
    WinRackFailure? SettingsFailure = null,
    bool HasScoopSocksCompatibilityWarning = false)
{
    /// <summary>
    /// Gets a value indicating whether every selected target succeeded without failure.
    /// </summary>
    public bool IsFullySucceeded => SettingsFailure is null && ScoopFailure is null && VfoxFailure is null;
}
