using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Coordinates reading, persisting, and syncing unified network proxy configuration across WinRack
/// (<c>settings.json</c> with DPAPI-protected credentials), Scoop (<c>config.json</c>), and <c>vfox</c> (<c>config.yaml</c>)
/// in strict lock order (<c>Settings → Scoop → Vfox</c>) without exposing credentials on process command lines or in logs.
/// </summary>
public interface IUnifiedProxyService
{
    /// <summary>
    /// Reads the current WinRack, Scoop, and <c>vfox</c> proxy state and returns a secret-redacted snapshot.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Current <see cref="UnifiedProxySnapshot"/> or a configuration/path failure.</returns>
    ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and applies a unified proxy change across Scoop and/or <c>vfox</c> sequentially
    /// in <c>Scoop → Vfox</c> order.
    /// </summary>
    /// <param name="request">Requested proxy state and target engines.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see cref="WinRackResult"/> failure with <see cref="WinRackErrorCode.ValidationFailed"/> before writing when
    /// the request is invalid; otherwise <see cref="UnifiedProxyApplyResult"/> containing per-engine status and
    /// a refreshed snapshot.
    /// </returns>
    ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(
        UnifiedProxyApplyRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves WinRack's unified proxy preference to <c>settings.json</c> (encrypting custom credentials via Windows DPAPI)
    /// and optionally syncs Scoop and <c>vfox</c> in strict <c>Settings → Scoop → Vfox</c> lock order.
    /// </summary>
    /// <param name="request">Unified proxy preference and sync targets.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured save and per-engine sync outcome with refreshed redacted snapshot.</returns>
    ValueTask<WinRackResult<UnifiedProxyApplyResult>> SaveAndSyncAsync(
        UnifiedProxySaveRequest request,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(
            WinRackErrorCode.GeneralError,
            "Unified proxy preference persistence is not implemented by this provider."));

    /// <summary>
    /// Syncs both Scoop and <c>vfox</c> from WinRack's currently saved unified proxy preference in <c>Scoop → Vfox</c> lock order.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured per-engine sync outcome with refreshed redacted snapshot.</returns>
    ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncAllFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(
            WinRackErrorCode.GeneralError,
            "Unified proxy sync is not implemented by this provider."));

    /// <summary>
    /// Syncs only Scoop (<c>config.json</c>) from WinRack's currently saved unified proxy preference.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured Scoop sync outcome with refreshed redacted snapshot.</returns>
    ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncScoopFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(
            WinRackErrorCode.GeneralError,
            "Unified proxy Scoop sync is not implemented by this provider."));

    /// <summary>
    /// Syncs only <c>vfox</c> (<c>config.yaml</c>) from WinRack's currently saved unified proxy preference.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured <c>vfox</c> sync outcome with refreshed redacted snapshot.</returns>
    ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncVfoxFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<UnifiedProxyApplyResult>(
            WinRackErrorCode.GeneralError,
            "Unified proxy vfox sync is not implemented by this provider."));
}
