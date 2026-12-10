using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Coordinates reading and applying network proxy configuration across Scoop (<c>config.json</c>)
/// and <c>vfox</c> (<c>config.yaml</c>) in strict lock order (<c>Scoop → Vfox</c>) without exposing credentials
/// on process command lines or in logs.
/// </summary>
public interface IUnifiedProxyService
{
    /// <summary>
    /// Reads the current Scoop and <c>vfox</c> proxy state and returns a secret-redacted snapshot.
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
}
