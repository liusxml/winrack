using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Launcher.Registry;

/// <summary>
/// Result of registering or removing the single-select classic Explorer context menu verb <c>AddToWinRack</c>.
/// </summary>
/// <param name="Changed"><see langword="true"/> when registry entries were added, updated, or removed.</param>
/// <param name="SnapshotId">Rollback snapshot identifier when recorded, or <see langword="null"/>.</param>
public sealed record ContextMenuMutationResult(
    bool Changed,
    string? SnapshotId);

/// <summary>
/// Manages user-mode Explorer classic context menu entries (<c>*\shell\AddToWinRack</c> and
/// <c>Directory\shell\AddToWinRack</c>) with explicit single-select enforcement.
/// </summary>
public interface IContextMenuRegistrar
{
    /// <summary>
    /// Checks whether the <c>AddToWinRack</c> classic context menu entries are currently registered under HKCU.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when both file and directory verbs exist with single-select configuration.</returns>
    ValueTask<WinRackResult<bool>> IsRegisteredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers or updates the <c>AddToWinRack</c> context menu entries for single files and directories.
    /// </summary>
    /// <param name="appExecutablePath">Full local path to <c>WinRack.App.exe</c>.</param>
    /// <param name="menuLabel">Optional localized menu caption (defaults to <c>Add to WinRack</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome including rollback snapshot identifier when modified.</returns>
    ValueTask<WinRackResult<ContextMenuMutationResult>> RegisterAsync(
        string appExecutablePath,
        string? menuLabel = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all <c>AddToWinRack</c> classic context menu keys from HKCU (<c>cleanup-host</c>).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome including rollback snapshot identifier when modified.</returns>
    ValueTask<WinRackResult<ContextMenuMutationResult>> UnregisterAsync(
        CancellationToken cancellationToken = default);
}
