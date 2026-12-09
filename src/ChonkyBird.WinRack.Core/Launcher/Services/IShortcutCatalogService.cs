using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Launcher.Models;

namespace ChonkyBird.WinRack.Core.Launcher.Services;

/// <summary>
/// Manages WinRack's persistent <c>shortcuts.json</c> manifest and synchronized <c>run/</c> shortcut files.
/// </summary>
public interface IShortcutCatalogService
{
    /// <summary>
    /// Loads <c>shortcuts.json</c>, backing up corrupted payloads to <c>shortcuts.corrupt-*.bak</c>
    /// and switching into read-only degraded mode until explicitly reset.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The loaded catalog state or a schema incompatibility error.</returns>
    ValueTask<WinRackResult<ShortcutCatalogLoadResult>> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and adds a new launcher alias entry alongside its synchronized <c>run/</c> shortcut file.
    /// </summary>
    /// <param name="request">Shortcut creation payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created catalog entry or a structured collision/validation error.</returns>
    ValueTask<WinRackResult<ShortcutEntry>> AddAsync(
        ShortcutUpsertRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and updates an existing launcher alias entry identified by <paramref name="aliasId"/>.
    /// </summary>
    /// <param name="aliasId">Unique shortcut entry identifier.</param>
    /// <param name="request">Updated shortcut properties.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated catalog entry or a structured error.</returns>
    ValueTask<WinRackResult<ShortcutEntry>> UpdateAsync(
        string aliasId,
        ShortcutUpsertRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a catalog entry by <paramref name="aliasId"/> and deletes its managed shortcut file in <c>run/</c>.
    /// </summary>
    /// <param name="aliasId">Unique shortcut entry identifier.</param>
    /// <param name="requireScoopManaged">
    /// When <see langword="true"/>, rejects removing <see cref="ShortcutOwner.UserCustom"/> entries with
    /// <see cref="WinRackErrorCode.RequiresInteractiveGui"/> (used by headless CLI).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The removed catalog entry or a structured error.</returns>
    ValueTask<WinRackResult<ShortcutEntry>> RemoveAsync(
        string aliasId,
        bool requireScoopManaged = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all <see cref="ShortcutOwner.ScoopManaged"/> entries associated with <paramref name="scoopAppName"/>.
    /// </summary>
    /// <param name="scoopAppName">Scoop package name whose managed shortcuts should be cleaned up.</param>
    /// <param name="scoopScope">Optional scope filter; <see langword="null"/> matches all scopes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Removed catalog entries.</returns>
    ValueTask<WinRackResult<IReadOnlyList<ShortcutEntry>>> RemoveByScoopAppAsync(
        string scoopAppName,
        ShortcutScoopScope? scoopScope = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs a strictly read-only health check across all registered catalog entries without mutating disk state.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Diagnostic items describing each entry's status.</returns>
    ValueTask<WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>>> InspectHealthAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resets a corrupted catalog out of read-only degraded mode by writing an empty schema-1 <c>shortcuts.json</c>
    /// while preserving any <c>shortcuts.corrupt-*.bak</c> backup files on disk.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The fresh empty shortcuts catalog document.</returns>
    ValueTask<WinRackResult<ShortcutsDocument>> ResetCorruptCatalogAsync(
        CancellationToken cancellationToken = default);
}
