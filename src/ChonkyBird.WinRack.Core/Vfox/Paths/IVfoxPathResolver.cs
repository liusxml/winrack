using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.Paths;

/// <summary>
/// Resolves <c>vfox</c> configuration home paths, executable locations, Scoop ownership, and CLI SemVer.
/// </summary>
public interface IVfoxPathResolver
{
    /// <summary>
    /// Resolves <c>vfox</c> home, <c>config.yaml</c>, executable path, and Scoop management flags synchronously
    /// without invoking external processes.
    /// </summary>
    /// <param name="settings">Optional WinRack settings supplying <c>customVfoxHome</c> and <c>customScoopRoot</c>.</param>
    /// <returns>The resolved environment metadata or a path validation failure.</returns>
    WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null);

    /// <summary>
    /// Resolves <c>vfox</c> paths and probes <c>vfox --version</c> if the executable exists.
    /// Returns <see cref="WinRackResult"/> success with <see cref="VfoxEnvironmentInfo.ExecutablePath"/> as
    /// <see langword="null"/> when <c>vfox</c> is not installed.
    /// </summary>
    /// <param name="settings">Optional WinRack settings.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The probed environment metadata.</returns>
    ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves and verifies that <c>vfox</c> exists locally and satisfies <c>SemVer &gt;= 1.1.0</c>,
    /// returning <see cref="WinRackErrorCode.VfoxNotFound"/> or <see cref="WinRackErrorCode.VfoxVersionTooOld"/> otherwise.
    /// </summary>
    /// <param name="settings">Optional WinRack settings.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Verified environment metadata ready for command execution.</returns>
    ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default);
}
