using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Updates;

/// <summary>
/// Result of a manual check for a newer WinRack GitHub Release.
/// </summary>
/// <param name="IsUpdateAvailable"><see langword="true"/> when a newer stable release was published.</param>
/// <param name="CurrentVersion">Normalized current application version.</param>
/// <param name="LatestVersion">Normalized latest stable release version.</param>
/// <param name="ReleaseUri">URL to the release page for manual download or Scoop update instructions.</param>
/// <param name="PublishedAtUtc">Optional release publication timestamp.</param>
public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    Uri ReleaseUri,
    DateTimeOffset? PublishedAtUtc);

/// <summary>
/// Checks manually for a newer WinRack release without performing background polling or auto-downloading binaries.
/// </summary>
public interface IManualUpdateChecker
{
    /// <summary>
    /// Performs a single read-only query against the configured GitHub Releases endpoint.
    /// </summary>
    /// <param name="currentVersion">Current installed semantic version.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="WinRackResult{T}"/> containing the comparison result or structured failure.</returns>
    Task<WinRackResult<UpdateCheckResult>> CheckForUpdatesAsync(
        string currentVersion,
        CancellationToken cancellationToken = default);
}
