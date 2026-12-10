using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Redacted, read-only snapshot of the current Scoop and <c>vfox</c> proxy configuration state.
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
    string? EffectiveEndpointDisplay);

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
/// Summarizes the outcome of applying a <see cref="UnifiedProxyApplyRequest"/> across Scoop and <c>vfox</c>.
/// </summary>
/// <param name="Snapshot">Refreshed redacted snapshot after applying all attempted updates.</param>
/// <param name="ScoopUpdated"><see langword="true"/> when Scoop's <c>config.json</c> was updated.</param>
/// <param name="VfoxUpdated"><see langword="true"/> when <c>vfox</c>'s <c>config.yaml</c> was updated.</param>
/// <param name="ScoopFailure">Structured Scoop write failure, if any.</param>
/// <param name="VfoxFailure">Structured <c>vfox</c> write failure, if any.</param>
public sealed record UnifiedProxyApplyResult(
    UnifiedProxySnapshot Snapshot,
    bool ScoopUpdated,
    bool VfoxUpdated,
    WinRackFailure? ScoopFailure,
    WinRackFailure? VfoxFailure)
{
    /// <summary>
    /// Gets a value indicating whether every selected target succeeded without failure.
    /// </summary>
    public bool IsFullySucceeded => ScoopFailure is null && VfoxFailure is null;
}
