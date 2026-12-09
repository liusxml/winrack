using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Launcher.Registry;

/// <summary>
/// Result of mutating the user's <c>HKCU\Environment\Path</c> entry for WinRack's <c>run/</c> directory.
/// </summary>
/// <param name="Changed"><see langword="true"/> if the registry <c>Path</c> value was modified.</param>
/// <param name="RunDirectory">Normalized <c>run/</c> directory path.</param>
/// <param name="SnapshotId">Rollback snapshot identifier when recorded, or <see langword="null"/>.</param>
/// <param name="BroadcastSucceeded"><see langword="true"/> if a <c>WM_SETTINGCHANGE</c> broadcast succeeded.</param>
public sealed record UserPathMutationResult(
    bool Changed,
    string RunDirectory,
    string? SnapshotId,
    bool BroadcastSucceeded);

/// <summary>
/// Manages registering and cleaning up WinRack's <c>run/</c> directory in user <c>PATH</c>
/// without modifying <c>HKCU\Environment\PATHEXT</c>.
/// </summary>
public interface IUserPathRegistrar
{
    /// <summary>
    /// Checks whether WinRack's <c>run/</c> directory is currently present in user <c>PATH</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when registered; otherwise <see langword="false"/>.</returns>
    ValueTask<WinRackResult<bool>> IsRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures WinRack's <c>run/</c> directory is present in user <c>PATH</c>, recording a rollback snapshot
    /// and broadcasting <c>WM_SETTINGCHANGE</c> (<c>Environment</c>) when mutated.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome including snapshot identifier and broadcast status.</returns>
    ValueTask<WinRackResult<UserPathMutationResult>> EnsureRunDirectoryRegisteredAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes WinRack's <c>run/</c> directory from user <c>PATH</c> (<c>cleanup-host</c>), preserving all other
    /// user <c>PATH</c> entries and leaving <c>PATHEXT</c> untouched.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome including snapshot identifier and broadcast status.</returns>
    ValueTask<WinRackResult<UserPathMutationResult>> RemoveRunDirectoryAsync(
        CancellationToken cancellationToken = default);
}
